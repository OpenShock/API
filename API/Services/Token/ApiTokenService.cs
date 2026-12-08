using System.Linq.Expressions;
using System.Net;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Constants;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.Audit;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Utils;

namespace OpenShock.API.Services.Token;

/// <summary>
/// Default implementation of <see cref="IApiTokenService"/>.
/// </summary>
public sealed class ApiTokenService : IApiTokenService
{
    private readonly OpenShockContext _db;
    private readonly IRedisPubService _redisPubService;
    private readonly IAuditService _auditService;

    /// <summary>
    /// DI Constructor
    /// </summary>
    /// <param name="db"></param>
    /// <param name="redisPubService"></param>
    /// <param name="auditService"></param>
    public ApiTokenService(OpenShockContext db, IRedisPubService redisPubService, IAuditService auditService)
    {
        _db = db;
        _redisPubService = redisPubService;
        _auditService = auditService;
    }

    private static readonly Expression<Func<ApiToken, TokenResponse>> ToTokenResponse = x => new TokenResponse
    {
        CreatedOn = x.CreatedAt,
        ValidUntil = x.ValidUntil,
        LastUsed = x.LastUsed ?? default,
        Permissions = x.Permissions,
        Name = x.Name,
        Id = x.Id
    };

    private static readonly Expression<Func<ApiToken, TokenResponseV2>> ToTokenResponseV2 = x => new TokenResponseV2
    {
        CreatedOn = x.CreatedAt,
        ValidUntil = x.ValidUntil,
        LastUsed = x.LastUsed,
        Permissions = x.Permissions,
        Name = x.Name,
        Id = x.Id,
        ShockerControl = new ShockerControlSettings
        {
            Paused = x.ShockerControlPaused,
            Intensity = new IntensityLimitSettings
            {
                Min = x.ShockerControlIntensityMin,
                Max = x.ShockerControlIntensityMax,
                Mode = x.ShockerControlIntensityMode
            },
            Duration = new DurationLimitSettings
            {
                Min = x.ShockerControlDurationMin,
                Max = x.ShockerControlDurationMax,
                Mode = x.ShockerControlDurationMode
            }
        }
    };

    /// <summary>
    /// The set of live (non-expired) tokens, optionally restricted to a single owner.
    /// Expired tokens are excluded everywhere - they can no longer authenticate and are
    /// treated as deleted. Callers pass the current user's id for owner-scoped (IDOR-safe) access,
    /// or <c>null</c> for unrestricted access (admin/system).
    /// </summary>
    private IQueryable<ApiToken> Tokens(Guid? ownerId)
    {
        // Mirror the expiry check in ApiTokenAuthentication (valid while ValidUntil >= now) so a token
        // is hidden here exactly when it can no longer authenticate.
        var query = _db.ApiTokens.Where(x => x.ValidUntil == null || x.ValidUntil >= DateTime.UtcNow);
        return ownerId.HasValue ? query.Where(x => x.UserId == ownerId.Value) : query;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<TokenResponse> ListTokensV1(Guid ownerId, CancellationToken cancellationToken) => Tokens(ownerId)
        .OrderBy(x => x.CreatedAt)
        .Select(ToTokenResponse)
        .AsAsyncEnumerable();

    /// <inheritdoc />
    public IAsyncEnumerable<TokenResponseV2> ListTokensV2(Guid ownerId, CancellationToken cancellationToken) => Tokens(ownerId)
        .OrderBy(x => x.CreatedAt)
        .Select(ToTokenResponseV2)
        .AsAsyncEnumerable();

    /// <inheritdoc />
    public Task<TokenResponse?> GetTokenV1(Guid tokenId, Guid? ownerId = null, CancellationToken cancellationToken = default) => Tokens(ownerId)
        .Where(x => x.Id == tokenId)
        .Select(ToTokenResponse)
        .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public Task<TokenResponseV2?> GetTokenV2(Guid tokenId, Guid? ownerId = null, CancellationToken cancellationToken = default) => Tokens(ownerId)
        .Where(x => x.Id == tokenId)
        .Select(ToTokenResponseV2)
        .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<TokenCreatedResponse> CreateTokenV1(Guid userId, IPAddress createdByIp, CreateTokenRequest body, CancellationToken cancellationToken)
    {
        var secret = CryptoUtils.RandomString(AuthConstants.ApiTokenLength);

        var tokenDto = new ApiToken
        {
            UserId = userId,
            Name = body.Name,
            TokenHash = HashingUtils.HashToken(secret),
            CreatedByIp = createdByIp,
            Permissions = body.Permissions.Distinct().ToList(),
            ValidUntil = body.ValidUntil?.ToUniversalTime()
        };

        await using (var transaction = await _db.Database.BeginTransactionAsync())
        {
            _db.ApiTokens.Add(tokenDto);
            await _db.SaveChangesAsync();

            await _auditService.LogAsync(
                userId,
                action: AuditAction.ApiTokenCreated,
                actorId: userId,
                metadata: new ApiTokenCreatedMetadata(tokenDto.Id, tokenDto.Name, tokenDto.Permissions.Select(p => PermissionTypeBindings.PermissionTypeToName[p].Name).ToList())
            );

            await transaction.CommitAsync();
        }

        return new TokenCreatedResponse
        {
            Id = tokenDto.Id,
            Name = tokenDto.Name,
            Token = secret,
            CreatedAt = tokenDto.CreatedAt,
            ValidUntil = tokenDto.ValidUntil,
            LastUsed = tokenDto.LastUsed ?? default,
            Permissions = tokenDto.Permissions
        };
    }

    /// <inheritdoc />
    public async Task<TokenCreatedResponseV2> CreateTokenV2(Guid userId, IPAddress createdByIp, CreateTokenRequestV2 body, CancellationToken cancellationToken)
    {
        var secret = CryptoUtils.RandomString(AuthConstants.ApiTokenLength);

        var tokenDto = new ApiToken
        {
            UserId = userId,
            Name = body.Name,
            TokenHash = HashingUtils.HashToken(secret),
            CreatedByIp = createdByIp,
            Permissions = body.Permissions.Distinct().ToList(),
            ValidUntil = body.ValidUntil?.ToUniversalTime()
        };
        body.ShockerControl.ApplyTo(tokenDto);

        await using (var transaction = await _db.Database.BeginTransactionAsync())
        {
            _db.ApiTokens.Add(tokenDto);
            await _db.SaveChangesAsync();

            await _auditService.LogAsync(
                userId,
                action: AuditAction.ApiTokenCreated,
                actorId: userId,
                metadata: new ApiTokenCreatedMetadata(tokenDto.Id, tokenDto.Name, tokenDto.Permissions.Select(p => PermissionTypeBindings.PermissionTypeToName[p].Name).ToList())
            );

            await transaction.CommitAsync();
        }

        return new TokenCreatedResponseV2
        {
            Id = tokenDto.Id,
            Name = tokenDto.Name,
            Token = secret,
            CreatedAt = tokenDto.CreatedAt,
            ValidUntil = tokenDto.ValidUntil,
            LastUsed = tokenDto.LastUsed,
            Permissions = tokenDto.Permissions,
            ShockerControl = ShockerControlSettings.FromToken(tokenDto)
        };
    }

    /// <inheritdoc />
    public async Task<bool> EditTokenV1(Guid tokenId, EditTokenRequest body, Guid? ownerId = null, CancellationToken cancellationToken = default)
    {
        var token = await Tokens(ownerId).FirstOrDefaultAsync(x => x.Id == tokenId, cancellationToken);
        if (token is null) return false;

        token.Name = body.Name;
        token.Permissions = body.Permissions.Distinct().ToList();
        await _db.SaveChangesAsync();

        await _redisPubService.SendAuthorityChanged(AuthorityChange.ApiToken(tokenId));

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> EditTokenV2(Guid tokenId, EditTokenRequestV2 body, Guid? ownerId = null, CancellationToken cancellationToken = default)
    {
        var token = await Tokens(ownerId).FirstOrDefaultAsync(x => x.Id == tokenId, cancellationToken);
        if (token is null) return false;

        token.Name = body.Name;
        token.Permissions = body.Permissions.Distinct().ToList();
        body.ShockerControl.ApplyTo(token);
        await _db.SaveChangesAsync();

        await _redisPubService.SendAuthorityChanged(AuthorityChange.ApiToken(tokenId));

        return true;
    }

    /// <inheritdoc />
    public async Task<bool?> SetTokenPaused(Guid tokenId, bool paused, Guid? ownerId = null, CancellationToken cancellationToken = default)
    {
        var nUpdated = await Tokens(ownerId)
            .Where(x => x.Id == tokenId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ShockerControlPaused, paused));
        if (nUpdated <= 0) return null;

        await _redisPubService.SendAuthorityChanged(AuthorityChange.ApiToken(tokenId));

        return paused;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteToken(Guid tokenId, Guid? actorId, Guid? ownerId = null, string? reason = null, CancellationToken cancellationToken = default)
    {
        // Capture the owner and name before deletion so the audit entry can record what was revoked.
        var info = await Tokens(ownerId)
            .Where(x => x.Id == tokenId)
            .Select(x => new { x.UserId, x.Name })
            .FirstOrDefaultAsync(cancellationToken);
        if (info is null) return false;

        await using (var transaction = await _db.Database.BeginTransactionAsync())
        {
            var nDeleted = await Tokens(ownerId).Where(x => x.Id == tokenId).ExecuteDeleteAsync();
            if (nDeleted <= 0) return false;

            await _auditService.LogAsync(
                info.UserId,
                action: AuditAction.ApiTokenDeleted,
                actorId: actorId ?? info.UserId,
                metadata: new ApiTokenDeletedMetadata(tokenId, info.Name),
                reason: reason
            );

            await transaction.CommitAsync();
        }

        // Revoked tokens must stop controlling any open live control connection.
        await _redisPubService.SendAuthorityChanged(AuthorityChange.ApiToken(tokenId));

        return true;
    }

    /// <inheritdoc />
    public async Task<int> DeleteTokensBySecrets(IReadOnlyList<string> secrets, CancellationToken cancellationToken = default)
    {
        var hashes = new string[secrets.Count];
        for (var i = 0; i < secrets.Count; i++)
        {
            hashes[i] = HashingUtils.HashToken(secrets[i]);
        }

        var tokenIds = await _db.ApiTokens
            .Where(x => hashes.Contains(x.TokenHash))
            .Select(x => x.Id)
            .ToArrayAsync(cancellationToken);

        var nDeleted = await _db.ApiTokens
            .Where(x => tokenIds.Contains(x.Id))
            .ExecuteDeleteAsync(cancellationToken);

        // Close the connections that are open with the leaked tokens. Announced together and not one after the
        // other: when Redis is down each announcement waits for a timeout, and those waits must not add up.
        await Task.WhenAll(tokenIds.Select(tokenId => _redisPubService.SendAuthorityChanged(AuthorityChange.ApiToken(tokenId))));

        return nDeleted;
    }
}
