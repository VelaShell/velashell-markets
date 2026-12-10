using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// 真 Mongo 夹具。环境变量 <c>MARKET_TEST_MONGO</c> 给了连接串才跑,没给就把用例记为「未判定」(跳过),
/// 于是不装 Mongo 的人照样能 <c>dotnet test</c>。单机 Mongo 即可,不需要副本集。
///
/// 给了连接串却连不上是**失败**而不是跳过:那说明人以为自己在测,其实什么也没测到。
///
/// 每个用例一个随机名字的库,用完即删。连接串里写的库名不会被用到。
/// </summary>
internal sealed class SalesMongoFixture : IAsyncDisposable
{
    /// <summary>连接串所在的环境变量。</summary>
    public const string EnvironmentVariable = "MARKET_TEST_MONGO";

    private readonly ServiceProvider _provider;
    private readonly string _databaseName;

    private SalesMongoFixture(ServiceProvider provider, string databaseName)
    {
        _provider = provider;
        _databaseName = databaseName;
        Db = provider.GetRequiredService<MarketDbContext>();
        // 删库之前必须确认删的是自己建的那个:连接串的解析口径一变,这里就可能指到别人的库上。
        Assert.AreEqual(databaseName, Db.Database.DatabaseNamespace.DatabaseName, "夹具没有落在自己的随机库上。");
    }

    /// <summary>经 <c>AddMongoContext</c> 建出来的上下文,序列化约定与线上同一套。</summary>
    public MarketDbContext Db { get; }

    /// <summary>开一个干净的库;没配环境变量时以「未判定」结束当前用例。</summary>
    /// <param name="configure">要改的客户端设置,例如订阅命令事件。</param>
    public static SalesMongoFixture Open(Action<MongoClientSettings>? configure = null)
    {
        string? connectionString = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Assert.Inconclusive($"没有设置 {EnvironmentVariable},跳过真 Mongo 用例。");
        }

        string databaseName = $"market-sales-test-{Guid.NewGuid():N}";
        MongoUrlBuilder url = new(connectionString);
        if (!string.IsNullOrEmpty(url.Username))
        {
            // 没写 authSource 时驱动拿库名当认证库;库名换成随机的之后就认证不过了。
            url.AuthenticationSource ??= url.DatabaseName ?? "admin";
        }
        url.DatabaseName = databaseName;

        ServiceCollection services = new();
        services.AddLogging();
        services.AddMongoContext<MarketDbContext>(url.ToString(), options => options.ClientSettings = configure);
        return new(services.BuildServiceProvider(), databaseName);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await Db.Client.DropDatabaseAsync(_databaseName);
        await _provider.DisposeAsync();
    }
}
