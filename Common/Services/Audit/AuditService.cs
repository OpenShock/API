using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils.Pagination;

namespace OpenShock.Common.Services.Audit;

public sealed class AuditService : IAuditService
{
    private static readonly IReadOnlyDictionary<string, SortFunc<UserAuditLog>> Sorters =
        new Dictionary<string, SortFunc<UserAuditLog>>(StringComparer.OrdinalIgnoreCase)
        {
            ["createdAt"] = (q, desc) => desc ? q.OrderByDescending(x => x.CreatedAt) : q.OrderBy(x => x.CreatedAt),
            ["action"] = (q, desc) => desc ? q.OrderByDescending(x => x.Action) : q.OrderBy(x => x.Action),
        };

    private const string DefaultSort = "createdAt";

    private readonly OpenShockContext _db;
    private readonly OpenShockReadContext _readDb;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public AuditService(OpenShockContext db, OpenShockReadContext readDb, IHttpContextAccessor httpContextAccessor)
    {
        _db = db;
        _readDb = readDb;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task LogAsync(
        Guid userId,
        AuditAction action,
        Guid? actorId,
        AuditMetadata? metadata,
        string? reason,
        CancellationToken cancellationToken)
    {
        var httpContext = _httpContextAccessor.HttpContext;

        _db.UserAuditLogs.Add(new UserAuditLog
        {
            UserId = userId,
            ActorId = actorId,
            Action = action,
            Reason = reason,
            IpAddress = httpContext?.Connection.RemoteIpAddress,
            UserAgent = httpContext?.Request.Headers.UserAgent,
            Metadata = metadata,
            CreatedAt = DateTime.UtcNow,
        });

        await _db.SaveChangesAsync(cancellationToken);
    }

    public Task<PagedResult<UserAuditLog>> GetPagedForUserAsync(
        Guid userId,
        PaginationQuery pagination,
        CancellationToken cancellationToken)
    {
        // History, so a replica a moment behind is fine
        return _readDb.UserAuditLogs
            .Where(x => x.UserId == userId)
            .ApplySort(pagination, Sorters, DefaultSort)
            .ThenBy(x => x.Id)
            .ToPagedResultAsync(pagination, cancellationToken);
    }

    public Task<PagedResult<UserAuditLog>> GetPagedAsync(
        Guid? userId,
        Guid? actorId,
        PaginationQuery pagination,
        CancellationToken cancellationToken)
    {
        var query = _readDb.UserAuditLogs.AsQueryable();

        if (userId.HasValue) query = query.Where(x => x.UserId == userId.Value);
        // Self-service actions store ActorId == UserId, so this matches both a user's own actions and
        // any moderator actions they performed. System actions (null ActorId) are excluded.
        if (actorId.HasValue) query = query.Where(x => x.ActorId == actorId.Value);

        return query
            .ApplySort(pagination, Sorters, DefaultSort)
            .ThenBy(x => x.Id)
            .ToPagedResultAsync(pagination, cancellationToken);
    }
}
