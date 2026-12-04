using System.Net.Mime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Common.Models;
using OpenShock.Common.Redis;
using OpenShock.Internal.Common.Problems;
using OpenShock.Common.OpenApi;

namespace OpenShock.API.Controller.Device;

public sealed partial class DeviceController
{
    /// <summary>
    /// Pair a device with a pair code.
    /// </summary>
    /// <param name="pairCode">The pair code to pair with.</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully assigned LCG node</response>
    /// <response code="404">No such pair code exists</response>
    [HttpGet("pair/{pairCode}", Name = "Pair")]
    [ApiVersion(1)]
    [AllowAnonymous]
    [OpenApiAudience(OpenApiAudience.Sdk)]
    [EnableRateLimiting("auth")]
    [EndpointName("PairDeviceByCode")]
    [ProducesResponseType<LegacyDataResponse<string>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PairCodeNotFound
    public async Task<IActionResult> Pair([FromRoute] string pairCode, CancellationToken cancellationToken)
    {
        return await PairInternal(pairCode, cancellationToken);
    }

    /// <summary>
    /// Pair a device with a pair code, legacy endpoint kept for backwards compatibility
    /// </summary>
    [HttpGet("~/{version:apiVersion}/pair/{pairCode}")]
    [ApiVersion(1)]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> PairDeprecated([FromRoute] string pairCode, CancellationToken cancellationToken)
    {
        return await PairInternal(pairCode, cancellationToken);
    }

    private async Task<IActionResult> PairInternal(string pairCode, CancellationToken cancellationToken)
    {
        var devicePairs = _redis.RedisCollection<DevicePair>();

        var pair = await devicePairs.FirstOrDefaultAsync(x => x.PairCode == pairCode);
        if (pair is null) return Problem(PairError.PairCodeNotFound);
        await devicePairs.DeleteAsync(pair);

        var device = await _db.Devices.Where(x => x.Id == pair.Id).Select(x => new { x.Token, x.OwnerId }).FirstOrDefaultAsync(cancellationToken);
        if (device is null) throw new Exception("Device not found for pair code");

        try
        {
            await _deviceUpdateService.UpdateDevice(device.OwnerId, pair.Id, DeviceUpdateType.Paired);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to emit paired update for device {DeviceId}", pair.Id);
        }

        return LegacyDataOk(device.Token);
    }
}
