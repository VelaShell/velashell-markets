using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// API 密钥存储的内存替身,供认证、管理与发布端点的离线测试复用。
/// 加锁并做深拷贝,同时暴露查询与更新计数供断言「坏串不查库」「Touch 节流」。
/// </summary>
internal sealed class InMemoryApiKeyStore : IApiKeyStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ApiKey> _keys = new(StringComparer.Ordinal);

    /// <summary><see cref="FindAsync" /> 累计被调用的次数。</summary>
    public int FindCalls { get; private set; }

    /// <summary><see cref="TouchAsync" /> 累计被调用的次数。</summary>
    public int TouchCalls { get; private set; }

    /// <summary>清零调用计数器。</summary>
    public void ResetCounters()
    {
        lock (_gate)
        {
            FindCalls = 0;
            TouchCalls = 0;
        }
    }

    /// <inheritdoc />
    public Task<ApiKey?> FindAsync(string keyId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            FindCalls++;
            return Task.FromResult(_keys.TryGetValue(keyId, out ApiKey? found) ? Clone(found) : null);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ApiKey>> ListAsync(string ownerSubject, int limit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            List<ApiKey> items = [.. _keys.Values
                .Where(k => string.Equals(k.OwnerSubject, ownerSubject, StringComparison.Ordinal))
                .OrderByDescending(k => k.CreatedAt)
                .Take(limit)
                .Select(Clone)];
            return Task.FromResult<IReadOnlyList<ApiKey>>(items);
        }
    }

    /// <inheritdoc />
    public Task<int> CountActiveAsync(string ownerSubject, DateTime nowUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            int count = _keys.Values.Count(k =>
                string.Equals(k.OwnerSubject, ownerSubject, StringComparison.Ordinal)
                && k.RevokedAt is null
                && k.ExpiresAt > nowUtc);
            return Task.FromResult(count);
        }
    }

    /// <inheritdoc />
    public Task<bool> TryInsertAsync(ApiKey key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(_keys.TryAdd(key.Id, Clone(key)));
        }
    }

    /// <inheritdoc />
    public Task<bool> RevokeAsync(string keyId, string revokedBySubject, string? reason, DateTime nowUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_keys.TryGetValue(keyId, out ApiKey? existing) || existing.RevokedAt is not null)
            {
                return Task.FromResult(false);
            }
            existing.RevokedAt = nowUtc;
            existing.RevokedBySubject = revokedBySubject;
            existing.RevokeReason = reason;
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task TouchAsync(string keyId, DateTime nowUtc, string? address, string? agent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            TouchCalls++;
            if (_keys.TryGetValue(keyId, out ApiKey? existing))
            {
                existing.LastUsedAt = nowUtc;
                existing.LastUsedAddress = address;
                existing.LastUsedAgent = agent;
            }
            return Task.CompletedTask;
        }
    }

    private static ApiKey Clone(ApiKey source) =>
        new()
        {
            Id = source.Id,
            OwnerSubject = source.OwnerSubject,
            Name = source.Name,
            SecretHash = source.SecretHash,
            Patterns = [.. source.Patterns],
            Permissions = [.. source.Permissions],
            CreatedAt = source.CreatedAt,
            ExpiresAt = source.ExpiresAt,
            RevokedAt = source.RevokedAt,
            RevokedBySubject = source.RevokedBySubject,
            RevokeReason = source.RevokeReason,
            LastUsedAt = source.LastUsedAt,
            LastUsedAddress = source.LastUsedAddress,
            LastUsedAgent = source.LastUsedAgent,
            PurgeAt = source.PurgeAt
        };
}
