using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Infrastructure.Persistence;

/// <summary>
/// 启动时给销售分成的集合建索引。只在该功能启用时注册 —— 没在用的功能不该往库里留东西。
///
/// 这里**没有唯一索引**:四个集合的唯一性全部落在 <c>_id</c> 上(见 <see cref="SalesOrder.MakeId" /> 等),
/// 所以索引没建上只会慢,不会错。
/// </summary>
public sealed class SalesIndexInitializer(MarketDbContext db, ILogger<SalesIndexInitializer> logger) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SalesOrders.Indexes.CreateOneAsync(new CreateIndexModel<SalesOrder>(
                Builders<SalesOrder>.IndexKeys.Ascending(o => o.PluginId).Descending(o => o.CreatedAt),
                new() { Name = "ix_sales_plugin_created" }), cancellationToken: cancellationToken).ConfigureAwait(false);

            await db.SalesOrders.Indexes.CreateOneAsync(new CreateIndexModel<SalesOrder>(
                Builders<SalesOrder>.IndexKeys.Ascending(o => o.PluginId).Ascending(o => o.Lines.Select(l => l.StatementId)),
                new() { Name = "ix_sales_open" }), cancellationToken: cancellationToken).ConfigureAwait(false);

            await db.SalesReporters.Indexes.CreateOneAsync(new CreateIndexModel<SalesReporter>(
                Builders<SalesReporter>.IndexKeys.Ascending(r => r.PluginId),
                new() { Name = "ix_reporter_plugin" }), cancellationToken: cancellationToken).ConfigureAwait(false);

            await db.SalesStatements.Indexes.CreateOneAsync(new CreateIndexModel<SalesStatement>(
                Builders<SalesStatement>.IndexKeys.Ascending(s => s.PluginId).Descending(s => s.Period),
                new() { Name = "ix_statement_plugin" }), cancellationToken: cancellationToken).ConfigureAwait(false);

            await db.SalesStatements.Indexes.CreateOneAsync(new CreateIndexModel<SalesStatement>(
                Builders<SalesStatement>.IndexKeys.Ascending(s => s.Status).Ascending(s => s.Period),
                new() { Name = "ix_statement_status" }), cancellationToken: cancellationToken).ConfigureAwait(false);

            logger.LogInformation("Sales indexes are in place.");
        }
        catch (MongoException ex)
        {
            logger.LogError(ex, "Failed to create sales indexes; sales queries will be slow.");
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
