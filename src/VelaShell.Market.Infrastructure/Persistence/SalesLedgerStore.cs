using MongoDB.Driver;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Infrastructure.Persistence;

/// <summary>
/// 账本的读写。只管「怎么读写库」,一条上报该不该记由调用方判;
/// 但判断依据在读与写之间可能变,所以两个写入都带着前提条件,条件不成立就返回 false、什么也不写。
///
/// 写入返回 true 就表示已经落稳(多数节点落了日志,见 <see cref="MarketDbContext" />)。库连不上、超时、凑不齐多数,一律抛
/// <see cref="SalesLedgerUnavailableException" />;这时**写没写进去是不知道的**,调用方只能让对方稍后重试。
/// </summary>
public interface ISalesLedgerStore
{
    /// <summary>按指纹取上报公钥;没有登记过返回 null。已吊销的也会返回,由调用方看状态。</summary>
    Task<SalesReporter?> FindReporterAsync(string keyId, CancellationToken cancellationToken);

    /// <summary>插件是否存在。</summary>
    Task<bool> PluginExistsAsync(string pluginId, CancellationToken cancellationToken);

    /// <summary>一个插件的全部比例历史,顺序不定。</summary>
    Task<IReadOnlyList<SalesRate>> GetRatesAsync(string pluginId, CancellationToken cancellationToken);

    /// <summary>按主键取订单;没有返回 null。</summary>
    Task<SalesOrder?> FindOrderAsync(string orderId, CancellationToken cancellationToken);

    /// <summary>
    /// 记一笔销售:插入整张订单。同一张订单已经存在时返回 false,原有的订单一个字段都不动。
    /// </summary>
    Task<bool> RecordSaleAsync(SalesOrder order, CancellationToken cancellationToken);

    /// <summary>
    /// 记一笔退款:追加账行,并同步两个累计数。只有订单的累计已退恰好还是
    /// <paramref name="refundedBeforeMinor" />、没有作废、也没有同键的账行时才写,否则返回 false —— 调用方应重读再判。
    /// </summary>
    /// <param name="orderId">订单主键。</param>
    /// <param name="refundedBeforeMinor">判定时读到的累计已退。</param>
    /// <param name="line">要追加的退款行,两个数都不为正。</param>
    /// <param name="cancellationToken">取消。</param>
    Task<bool> RecordRefundAsync(string orderId, long refundedBeforeMinor, SalesLine line, CancellationToken cancellationToken);

    /// <summary>
    /// 等一张订单上此前的写入全部落稳。应答「已经入过账」之前必须先过这一步:
    /// 当初写它的那一次可能正是没落稳才失败的,订单虽然读得到,却还可能丢。
    /// </summary>
    Task ConfirmAsync(string orderId, CancellationToken cancellationToken);
}

/// <summary>账本暂时不可用,或者一次写入没能确认落稳。稍后重试即可,不会记重。</summary>
public sealed class SalesLedgerUnavailableException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>
    /// 驱动抛的这个异常算不算「暂时不可用」:写关注没满足、超时、连不上、主节点切换 —— 等一等自己会好。
    /// 命令被拒、鉴权没过、配置不对都不算:等多久也不会好,得让人看见是真出了错。
    /// </summary>
    public static bool IsCause(Exception ex) =>
        ex switch
        {
            // 它是「连不上」的一个子类,要先挑出来。
            MongoAuthenticationException => false,
            TimeoutException or MongoConnectionException or MongoExecutionTimeoutException => true,
            MongoWaitQueueFullException or MongoConnectionPoolPausedException => true,
            MongoNotPrimaryException or MongoNodeIsRecoveringException or MongoWriteConcernException => true,
            MongoWriteException write => write.WriteConcernError is not null
                                         || write.WriteError?.Category == ServerErrorCategory.ExecutionTimeout,
            // 驱动自己认定「重试可能成」的那些,多半也是切换途中。
            MongoException mongo => mongo.HasErrorLabel("RetryableWriteError"),
            _ => false
        };
}

/// <summary>
/// 账本的 Mongo 实现。每次记账都是**一次单文档原子写**,不用多文档事务(单机 Mongo 也成立)。
/// </summary>
public sealed class SalesLedgerStore(MarketDbContext db) : ISalesLedgerStore
{
    /// <inheritdoc />
    public Task<SalesReporter?> FindReporterAsync(string keyId, CancellationToken cancellationToken) =>
        GuardAsync<SalesReporter?>(async () =>
            await db.SalesReporters.Find(r => r.Id == keyId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public Task<bool> PluginExistsAsync(string pluginId, CancellationToken cancellationToken) =>
        GuardAsync(async () =>
            await db.Plugins.Find(p => p.Id == pluginId).Limit(1).CountDocumentsAsync(cancellationToken).ConfigureAwait(false) > 0);

    /// <inheritdoc />
    /// <remarks>取整个文档而不是投影:投影绕开类映射上的 Utc 标注,时间读出来会变成本地时间。</remarks>
    public Task<IReadOnlyList<SalesRate>> GetRatesAsync(string pluginId, CancellationToken cancellationToken) =>
        GuardAsync<IReadOnlyList<SalesRate>>(async () =>
            await db.SalesRates.Find(r => r.PluginId == pluginId).ToListAsync(cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public Task<SalesOrder?> FindOrderAsync(string orderId, CancellationToken cancellationToken) =>
        GuardAsync<SalesOrder?>(async () =>
            await db.SalesOrders.Find(o => o.Id == orderId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public Task<bool> RecordSaleAsync(SalesOrder order, CancellationToken cancellationToken) =>
        GuardAsync(async () =>
        {
            try
            {
                // 直接插,让 _id 去判重。先查再插的话,两次重复上报会同时查到「没有」。
                await db.SalesOrders.InsertOneAsync(order, cancellationToken: cancellationToken).ConfigureAwait(false);
                return true;
            }
            // 撞主键的同时还报了写关注错误:已有的那张也没落稳,当场就该算不可用,不必再去读。
            catch (MongoWriteException ex) when (ex is { WriteError.Category: ServerErrorCategory.DuplicateKey, WriteConcernError: null })
            {
                return false;
            }
        });

    /// <inheritdoc />
    public Task<bool> RecordRefundAsync(
        string orderId, long refundedBeforeMinor, SalesLine line, CancellationToken cancellationToken)
    {
        FilterDefinitionBuilder<SalesOrder> f = Builders<SalesOrder>.Filter;
        // 累计已退只会涨(每笔退款至少 1),所以「还等于读到的那个值」就等于「从读到现在没有别的退款进来」,
        // 判定时算的超退与冲回因此仍然成立。作废不动累计数,要单独判。
        FilterDefinition<SalesOrder> unchanged = f.And(
            f.Eq(o => o.Id, orderId),
            f.Eq(o => o.RefundedMinor, refundedBeforeMinor),
            f.Eq(o => o.VoidedAt, null),
            f.Not(f.ElemMatch(o => o.Lines, l => l.Key == line.Key)));
        // 账行里退款是负数,累计数是正数。
        UpdateDefinition<SalesOrder> append = Builders<SalesOrder>.Update
            .Push(o => o.Lines, line)
            .Inc(o => o.RefundedMinor, -line.AmountMinor)
            .Inc(o => o.RefundedCommissionMinor, -line.CommissionMinor);
        return GuardAsync(async () =>
        {
            UpdateResult result = await db.SalesOrders.UpdateOneAsync(unchanged, append, cancellationToken: cancellationToken)
                                          .ConfigureAwait(false);
            return result.ModifiedCount == 1;
        });
    }

    /// <inheritdoc />
    /// <remarks>
    /// 做法是发一个注定什么都不改的更新(<c>$setOnInsert</c> 而不插入)。带写关注的更新哪怕没改动任何东西,
    /// 服务端也会等到此前的写入都满足写关注才应答,等不到就报写关注错误。
    /// 光靠「读多数」不够:单机 Mongo 上刚写进内存、日志还没落盘的也读得到。
    /// </remarks>
    public Task ConfirmAsync(string orderId, CancellationToken cancellationToken) =>
        GuardAsync(async () =>
        {
            UpdateResult result = await db.SalesOrders.UpdateOneAsync(
                o => o.Id == orderId, Builders<SalesOrder>.Update.SetOnInsert(o => o.Id, orderId),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return result.MatchedCount == 1
                ? true
                : throw new SalesLedgerUnavailableException("订单读到过,现在又不在了 —— 当初那次写入没有落稳。");
        });

    // 写关注没满足、主节点换了、连不上、超时,驱动抛的类型各不相同,对调用方却是同一个意思:稍后再来。
    private static async Task<T> GuardAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception ex) when (SalesLedgerUnavailableException.IsCause(ex))
        {
            throw new SalesLedgerUnavailableException("账本暂时不可用,或写入没能确认落稳。", ex);
        }
    }
}
