using System.Diagnostics;
using System.Globalization;
using System.Net.Mime;
using OpenShock.Common.Constants;
using OpenShock.Common.Options;
using OpenShock.Common.Results;

namespace OpenShock.API.Services.Avatars;

/// <summary>
/// Runs the avatar processor (<c>AvatarProcessor/</c>, a Rust program) once per upload: the image goes in
/// on stdin, the avatar comes out on stdout (a WebP, animated if the upload was), and the exit code says
/// what happened.
/// </summary>
/// <remarks>
/// Decoding an image a stranger sent is the riskiest thing the API does with an upload, so it does not
/// happen in this process, which holds the database and every session. The processor is given none of the
/// API's environment, so it starts without the connection strings and secrets in it, and whatever goes
/// wrong in there ends with that process.
/// </remarks>
public sealed class AvatarProcessorProcess : IAvatarImageProcessor, IDisposable
{
    // The processor's exit codes, see AvatarProcessor/src/main.rs.
    private const int ExitOk = 0;
    private const int ExitInvalidImage = 2;
    private const int ExitDimensionsTooLarge = 3;
    private const int ExitInputTooLarge = 4;
    private const int ExitAnimationTooLarge = 5;

    /// <summary>
    /// A still avatar is a few dozen KiB, and the processor refuses an animated one above 8 MiB itself.
    /// This is only there so that a processor gone wrong cannot fill memory.
    /// </summary>
    private const int MaxOutputBytes = 9 * 1024 * 1024;

    private const int MaxErrorOutputChars = 2048;

    /// <summary>
    /// The largest still image allowed takes about a second, a long animation of large frames a good deal
    /// more. Anything near this is stuck, or not worth waiting for.
    /// </summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How many run at once. Each decodes a whole image into memory and encodes on several cores, so more
    /// uploads than this wait their turn.
    /// </summary>
    private const int MaxConcurrency = 2;

    /// <summary>
    /// How long an upload waits its turn before it is turned away. Every one that waits holds its image in
    /// memory, so a burst of uploads is told to come back instead of piling up.
    /// </summary>
    public static readonly TimeSpan MaxWaitForTurn = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _concurrency = new(MaxConcurrency, MaxConcurrency);
    private readonly ILogger<AvatarProcessorProcess> _logger;

    public AvatarProcessorProcess(AvatarOptions options, ILogger<AvatarProcessorProcess> logger)
    {
        _logger = logger;
        ExecutablePath = ResolveExecutablePath(options);
    }

    /// <summary>Where the processor is expected. Whether it is there is for the caller to check.</summary>
    public string ExecutablePath { get; }

    public static string ResolveExecutablePath(AvatarOptions options)
    {
        if (!string.IsNullOrEmpty(options.ProcessorPath)) return Path.GetFullPath(options.ProcessorPath);

        var fileName = OperatingSystem.IsWindows() ? "openshock-avatar-processor.exe" : "openshock-avatar-processor";
        return Path.Combine(AppContext.BaseDirectory, fileName);
    }

    public async Task<Union6<ProcessedAvatar, InvalidImage, ImageDimensionsTooLarge, ImageTooLarge, AnimationTooLarge, AvatarProcessorBusy>> ProcessAsync(byte[] image, CancellationToken cancellationToken = default)
    {
        if (image.Length > ApiHardLimits.AvatarUploadMaxBytes) return new ImageTooLarge();

        var isTurn = await _concurrency.WaitAsync(MaxWaitForTurn, cancellationToken);
        if (!isTurn) return new AvatarProcessorBusy();

        try
        {
            return await RunAsync(image, cancellationToken);
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private async Task<Union6<ProcessedAvatar, InvalidImage, ImageDimensionsTooLarge, ImageTooLarge, AnimationTooLarge, AvatarProcessorBusy>> RunAsync(byte[] image, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ExecutablePath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Not the API's own, which may be where it keeps files.
            WorkingDirectory = Path.GetTempPath()
        };
        startInfo.ArgumentList.Add("--size");
        startInfo.ArgumentList.Add(ApiHardLimits.AvatarSize.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--animated-size");
        startInfo.ArgumentList.Add(ApiHardLimits.AvatarAnimatedSize.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--max-dimension");
        startInfo.ArgumentList.Add(ApiHardLimits.AvatarUploadMaxDimension.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--max-input-bytes");
        startInfo.ArgumentList.Add(ApiHardLimits.AvatarUploadMaxBytes.ToString(CultureInfo.InvariantCulture));

        // The API's environment holds connection strings and secrets. The processor needs none of it.
        startInfo.Environment.Clear();

        using var process = new Process();
        process.StartInfo = startInfo;
        process.Start();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);

        try
        {
            // All three at once: the processor may stop reading, or start writing, at any point, and a pipe
            // nobody is on the other end of blocks whoever is using it.
            var writeInput = WriteInputAsync(process, image, timeout.Token);
            var readOutput = ReadOutputAsync(process, timeout.Token);
            var readError = ReadErrorOutputAsync(process, timeout.Token);

            await Task.WhenAll(writeInput, readOutput, readError);
            await process.WaitForExitAsync(timeout.Token);

            var output = await readOutput;
            var errorOutput = await readError;

            switch (process.ExitCode)
            {
                case ExitOk when output is not null && IsWebP(output):
                    return new ProcessedAvatar(output, MediaTypeNames.Image.Webp);
                case ExitInvalidImage:
                    return new InvalidImage();
                case ExitDimensionsTooLarge:
                    return new ImageDimensionsTooLarge();
                case ExitInputTooLarge:
                    return new ImageTooLarge();
                case ExitAnimationTooLarge:
                    return new AnimationTooLarge();
                default:
                    throw new AvatarProcessorException($"The avatar processor failed with exit code {process.ExitCode}: {errorOutput}");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AvatarProcessorException($"The avatar processor did not finish within {Timeout.TotalSeconds} seconds");
        }
        finally
        {
            // Whichever way this ended, the processor must not outlive it.
            KillIfRunning(process);
        }
    }

    private static async Task WriteInputAsync(Process process, byte[] image, CancellationToken cancellationToken)
    {
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(image, cancellationToken);
            await process.StandardInput.BaseStream.FlushAsync(cancellationToken);
        }
        catch (IOException)
        {
            // The processor stopped reading, because it has seen enough to refuse the image or because it
            // died. Its exit code says which.
        }
        finally
        {
            try
            {
                // Closing is what tells the processor the image is complete.
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // Same as above.
            }
        }
    }

    /// <summary>What the processor wrote, or null if it wrote more than an avatar can be.</summary>
    private static async Task<byte[]?> ReadOutputAsync(Process process, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        var tooMuch = false;

        while (true)
        {
            var read = await process.StandardOutput.BaseStream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;

            // Past the limit the rest is still read, and thrown away, so the processor is not left blocked
            // on a full pipe until the timeout.
            if (tooMuch || output.Length + read > MaxOutputBytes)
            {
                tooMuch = true;
                continue;
            }

            output.Write(buffer, 0, read);
        }

        return tooMuch ? null : output.ToArray();
    }

    private static async Task<string> ReadErrorOutputAsync(Process process, CancellationToken cancellationToken)
    {
        var buffer = new char[MaxErrorOutputChars];
        var length = 0;

        while (true)
        {
            // Past the limit this keeps reading into the last character, for the same reason as above.
            var offset = Math.Min(length, MaxErrorOutputChars - 1);
            var read = await process.StandardError.ReadAsync(buffer.AsMemory(offset), cancellationToken);
            if (read == 0) break;

            length = Math.Min(length + read, MaxErrorOutputChars);
        }

        return new string(buffer, 0, length).Trim();
    }

    /// <summary>A WebP file is a RIFF container (<c>RIFF</c>, then four bytes of length) of type <c>WEBP</c>.</summary>
    private static bool IsWebP(byte[] data) => data.Length > 12 && data.AsSpan(0, 4).SequenceEqual("RIFF"u8) && data.AsSpan(8, 4).SequenceEqual("WEBP"u8);

    private void KillIfRunning(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It exited in between, or cannot be killed. Either way there is nothing more to do here.
            _logger.LogDebug(e, "Could not kill the avatar processor");
        }
    }

    public void Dispose() => _concurrency.Dispose();
}

/// <summary>The avatar processor failed in a way that is not about the uploaded image.</summary>
public sealed class AvatarProcessorException(string message) : Exception(message);
