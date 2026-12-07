using Microsoft.EntityFrameworkCore;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Internal.Common.Utils;

namespace OpenShock.Common.Services.Device;

public sealed class DeviceService : IDeviceService
{
    private readonly OpenShockContext _db;
    private readonly IRedisPubService _redisPubService;

    /// <summary>
    /// DI Constructor
    /// </summary>
    /// <param name="db"></param>
    /// <param name="redisPubService"></param>
    public DeviceService(OpenShockContext db, IRedisPubService redisPubService)
    {
        _db = db;
        _redisPubService = redisPubService;
    }

    /// <inheritdoc />
    public async Task<IList<Guid>> GetSharedUserIdsAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var sharedUsers = await _db.UserShares.AsNoTracking().Where(x => x.Shocker.DeviceId == deviceId).GroupBy(x => x.SharedWithUserId)
            .Select(x => x.Key)
            .ToListAsync(cancellationToken);
        return sharedUsers;
    }

    public async Task<IList<Guid>> GetPublicShareIdsAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        return await _db.PublicShareShockerMappings.AsNoTracking().Where(x => x.Shocker.DeviceId == deviceId)
            .Select(x => x.PublicShareId)
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string?> RegenerateTokenAsync(Guid ownerId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(x => x.OwnerId == ownerId && x.Id == deviceId, cancellationToken);
        if (device is null) return null;

        device.Token = CryptoUtils.RandomString(256);

        var affected = await _db.SaveChangesAsync(cancellationToken);
        if (affected <= 0) throw new Exception("Failed to save regenerated token");

        // The gateway closes a hub that is still connected with the old token.
        await _redisPubService.SendAuthorityChanged(AuthorityChange.Device(device.Id));

        return device.Token;
    }
}
