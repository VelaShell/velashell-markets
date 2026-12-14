using MongoDB.Driver;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Infrastructure.Persistence;

/// <summary>
/// API 密钥的持久化存储。收在接口后面,让认证处理器、管理端点与权限判定测试都能在无库环境下跑通。
/// </summary>
public interface IApiKeyStore
{
    /// <summary>按主键 keyId 查找密钥;不存在返回 null。已吊销或已过期的也会返回,由调用方区分状态。</summary>
    Task<ApiKey?> FindAsync(string keyId, CancellationToken cancellationToken);

    /// <summary>列出指定所有者的密钥,按 <see cref="ApiKey.CreatedAt" /> 倒序,最多返回 <paramref name="limit" /> 条。</summary>
    Task<IReadOnlyList<ApiKey>> ListAsync(string ownerSubject, int limit, CancellationToken cancellationToken);

    /// <summary>统计指定所有者当前有效(未吊销且 <c>ExpiresAt &gt; nowUtc</c>)的密钥数。</summary>
    Task<int> CountActiveAsync(string ownerSubject, DateTime nowUtc, CancellationToken cancellationToken);

    /// <summary>尝试插入一把新密钥;主键 keyId 撞库时返回 false 而不覆盖原记录。</summary>
    Task<bool> TryInsertAsync(ApiKey key, CancellationToken cancellationToken);

    /// <summary>
    /// 原子吊销一把密钥:只对尚未吊销(<c>RevokedAt == null</c>)的记录生效并返回 true;
    /// 不存在或此前已吊销则返回 false,绝不覆写首次吊销的时间与原因。
    /// </summary>
    Task<bool> RevokeAsync(string keyId, string revokedBySubject, string? reason, DateTime nowUtc, CancellationToken cancellationToken);

    /// <summary>更新密钥的最后使用时间、来源地址与客户端标识。</summary>
    Task TouchAsync(string keyId, DateTime nowUtc, string? address, string? agent, CancellationToken cancellationToken);
}

/// <summary>API 密钥的 MongoDB 实现。</summary>
public sealed class ApiKeyStore(MarketDbContext db) : IApiKeyStore
{
    /// <inheritdoc />
    public async Task<ApiKey?> FindAsync(string keyId, CancellationToken cancellationToken) =>
        await db.ApiKeys.Find(k => k.Id == keyId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ApiKey>> ListAsync(string ownerSubject, int limit, CancellationToken cancellationToken) =>
        await db.ApiKeys.Find(k => k.OwnerSubject == ownerSubject)
                .SortByDescending(k => k.CreatedAt)
                .Limit(limit)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<int> CountActiveAsync(string ownerSubject, DateTime nowUtc, CancellationToken cancellationToken) =>
        (int)await db.ApiKeys
                     .CountDocumentsAsync(k => k.OwnerSubject == ownerSubject && k.RevokedAt == null && k.ExpiresAt > nowUtc,
                         cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> TryInsertAsync(ApiKey key, CancellationToken cancellationToken)
    {
        try
        {
            await db.ApiKeys.InsertOneAsync(key, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> RevokeAsync(string keyId, string revokedBySubject, string? reason, DateTime nowUtc, CancellationToken cancellationToken)
    {
        UpdateResult result = await db.ApiKeys.UpdateOneAsync(
            k => k.Id == keyId && k.RevokedAt == null,
            Builders<ApiKey>.Update
                            .Set(k => k.RevokedAt, nowUtc)
                            .Set(k => k.RevokedBySubject, revokedBySubject)
                            .Set(k => k.RevokeReason, reason),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ModifiedCount == 1;
    }

    /// <inheritdoc />
    public Task TouchAsync(string keyId, DateTime nowUtc, string? address, string? agent, CancellationToken cancellationToken) =>
        db.ApiKeys.UpdateOneAsync(
            k => k.Id == keyId,
            Builders<ApiKey>.Update
                            .Set(k => k.LastUsedAt, nowUtc)
                            .Set(k => k.LastUsedAddress, address)
                            .Set(k => k.LastUsedAgent, agent),
            cancellationToken: cancellationToken);
}
