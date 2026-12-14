using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Infrastructure.Persistence;

/// <summary>
/// 启动时给 <c>api.keys</c> 集合建索引。只在 API 密钥功能启用时注册 —— 没在用的功能不该往库里留东西。
/// 建索引失败只记错误日志不阻止启动,与 <see cref="MarketIndexInitializer" />、<see cref="SalesIndexInitializer" /> 口径一致。
/// </summary>
public sealed class ApiKeyIndexInitializer(MarketDbContext db, ILogger<ApiKeyIndexInitializer> logger) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.ApiKeys.Indexes.CreateOneAsync(new CreateIndexModel<ApiKey>(
                Builders<ApiKey>.IndexKeys.Ascending(k => k.OwnerSubject).Descending(k => k.CreatedAt),
                new() { Name = "ix_owner_created" }), cancellationToken: cancellationToken).ConfigureAwait(false);

            await db.ApiKeys.Indexes.CreateOneAsync(new CreateIndexModel<ApiKey>(
                Builders<ApiKey>.IndexKeys.Ascending(k => k.PurgeAt),
                new() { Name = "ttl_purge", ExpireAfter = TimeSpan.Zero }), cancellationToken: cancellationToken).ConfigureAwait(false);

            logger.LogInformation("API key indexes are in place.");
        }
        catch (MongoException ex)
        {
            logger.LogError(ex, "Failed to create API key indexes; API key queries or TTL cleanup may be degraded.");
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
