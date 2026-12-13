namespace OpenShock.Common.Options;

/// <summary>
/// Where the images users upload as their avatar are kept and served from, and what is shown for users
/// who have none. Optional: without it nobody can upload one, and every user is shown their Gravatar,
/// or the OpenShock icon if they turned Gravatar off.
/// </summary>
/// <remarks>
/// Each host reads the part it needs. The API needs all of it. The gateway only builds links, so it needs
/// <see cref="PublicBaseUrl"/> and <see cref="GravatarEnabled"/> (and <see cref="KeyPrefix"/>, if changed).
/// Cron deletes the avatars of the accounts it deletes, so it needs <see cref="S3"/> as well.
/// </remarks>
public sealed class AvatarOptions
{
    public const string SectionName = "OpenShock:Avatars";

    /// <summary>
    /// The URL browsers load the bucket's objects from, such as a CDN or a custom domain in front of it.
    /// An avatar's URL is this followed by its object key.
    /// </summary>
    public Uri? PublicBaseUrl { get; init; }

    /// <summary>Put in front of every object key, so the bucket can hold other things as well.</summary>
    public string KeyPrefix { get; init; } = "avatars/";

    /// <summary>The bucket avatars are written to. Any S3-compatible service works.</summary>
    public AvatarS3Options? S3 { get; init; }

    /// <summary>
    /// Path of the avatar processor executable (built from <c>AvatarProcessor/</c>). Defaults to the one
    /// next to the API's own files, which is where the build and the container image put it.
    /// </summary>
    public string? ProcessorPath { get; init; }

    /// <summary>
    /// Whether users without an avatar of their own are shown their Gravatar, which each of them can
    /// turn off for themselves. When false nobody's is, and no image is ever loaded from Gravatar: such
    /// users are shown the OpenShock icon.
    /// </summary>
    public bool GravatarEnabled { get; init; } = true;

    /// <summary>
    /// Lets the weekly cleanup delete avatars no user points at even when they are more than half of the
    /// bucket, which it otherwise takes for a wrong bucket or database and refuses. For Cron, and only for
    /// as long as it takes to clear a backlog that was checked to be real.
    /// </summary>
    public bool AllowMassOrphanDeletion { get; init; }

    /// <summary>Whether avatars can be linked to, which is all the gateway needs.</summary>
    public bool CanServe => PublicBaseUrl is not null;

    /// <summary>Whether avatars can be written and deleted.</summary>
    public bool CanStore => PublicBaseUrl is not null && S3 is not null;
}

public sealed class AvatarS3Options
{
    /// <summary>
    /// The S3 API endpoint, for example <c>https://ACCOUNT_ID.r2.cloudflarestorage.com</c> or
    /// <c>http://minio:9000</c>.
    /// </summary>
    public Uri? ServiceUrl { get; init; }

    /// <summary>The region requests are signed for. <c>auto</c> for Cloudflare R2, <c>us-east-1</c> for MinIO.</summary>
    public string Region { get; init; } = "auto";

    public string? Bucket { get; init; }
    public string? AccessKeyId { get; init; }
    public string? SecretAccessKey { get; init; }

    /// <summary>
    /// Address the bucket as <c>endpoint/bucket/key</c> instead of <c>bucket.endpoint/key</c>. MinIO needs
    /// this unless it is set up for virtual-host addressing.
    /// </summary>
    public bool ForcePathStyle { get; init; }
}
