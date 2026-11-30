using Microsoft.EntityFrameworkCore;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.Services.Device;

public sealed class DeviceService : IDeviceService
{
    private readonly OpenShockContext _db;

    /// <summary>
    /// DI Constructor
    /// </summary>
    /// <param name="db"></param>
    public DeviceService(OpenShockContext db)
    {
        _db = db;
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
}
