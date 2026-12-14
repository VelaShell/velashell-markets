using EasilyNET.Mongo.Core;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Servers;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Infrastructure.Persistence;

/// <summary>
/// 市场业务库。沿用 EasilyNET 的 <see cref="MongoContext" />(与 EasilyNET 生态一致的注册方式与序列化约定)。
/// </summary>
public sealed class MarketDbContext : MongoContext
{
    // 账是丢不起的:上报方收到 200 就再也不会重发。所以必须多数节点都落了日志才算写成,
    // 不跟随服务端的默认值 —— 「主 + 从 + 仲裁」的默认是主节点内存里有了就应答,主节点一挂就没了。
    // 超时必须给:从节点停着时「多数」凑不齐,不给就一直等。超时 = 没写稳,宁可让对方重试。
    private static readonly WriteConcern JournaledMajority =
        WriteConcern.WMajority.With(wTimeout: TimeSpan.FromSeconds(5), journal: true);

    // 单机 Mongo 上「多数」就是它自己,而且服务端见到「多数」会连 journal 一起忽略、写进内存就应答
    // (mongo 8.3 实测:进程被杀会丢掉最后十毫秒左右的账),所以单机要明说「一个节点、落日志」。
    private static readonly WriteConcern JournaledStandalone = WriteConcern.W1.With(journal: true);

    /// <summary>插件条目,主键即插件 id。</summary>
    public IMongoCollection<Plugin> Plugins => GetCollection<Plugin>("plugins");

    /// <summary>插件版本。</summary>
    public IMongoCollection<PluginVersion> Versions => GetCollection<PluginVersion>("plugin.versions");

    /// <summary>评价。</summary>
    public IMongoCollection<Review> Reviews => GetCollection<Review>("plugin.reviews");

    /// <summary>发布用 API 密钥,主键即 keyId。</summary>
    public IMongoCollection<ApiKey> ApiKeys => GetCollection<ApiKey>("api.keys");

    /// <summary>销售订单,主键 <c>{pluginId}:{orderRef}</c>。</summary>
    public IMongoCollection<SalesOrder> SalesOrders => GetLedger<SalesOrder>("sales.orders");

    /// <summary>分成比例的历史,只增不改。</summary>
    public IMongoCollection<SalesRate> SalesRates => GetLedger<SalesRate>("sales.rates");

    /// <summary>上报公钥,主键即 kid。</summary>
    public IMongoCollection<SalesReporter> SalesReporters => GetLedger<SalesReporter>("sales.reporters");

    /// <summary>结算单,主键 <c>{pluginId}:{period}:{currency}</c>。</summary>
    public IMongoCollection<SalesStatement> SalesStatements => GetLedger<SalesStatement>("sales.statements");

    /// <summary>
    /// 取一个账务集合。读也只读多数节点已确认的:主节点上写了还没过半的那些随时可能被回滚,
    /// 照着它应答「已经入过账」等于白说。
    /// </summary>
    private IMongoCollection<T> GetLedger<T>(string name) =>
        GetCollection<T>(name)
            .WithWriteConcern(LedgerWriteConcern(Client.Cluster.Description))
            .WithReadConcern(ReadConcern.Majority)
            .WithReadPreference(ReadPreference.Primary);

    /// <summary>
    /// 账务集合该用哪种写关注。只有**确知**连的是单机才放宽;还没连上、看不出来的,一律按严的来。
    ///
    /// 看的是服务器自己报的类型,不是集群的类型:连接串带 <c>directConnection=true</c> 时,连着副本集的主节点,
    /// 驱动也把集群报成单机 —— 信了它,没复制出去的账就会被当成落稳了。
    /// </summary>
    public static WriteConcern LedgerWriteConcern(ClusterDescription cluster) =>
        cluster.Servers is [{ Type: ServerType.Standalone }] ? JournaledStandalone : JournaledMajority;
}
