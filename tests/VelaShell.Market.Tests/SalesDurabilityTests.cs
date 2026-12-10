using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Events;
using MongoDB.Driver.Core.Servers;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// 账落没落稳。上报方收到 200 就再也不会重发,所以:没确认落稳的绝不能回 200,也不能回「放弃」类的码。
/// </summary>
/// <remarks>
/// 标着「故障点」的几条要服务端模拟「写关注没满足」,只有加了 <c>--setParameter enableTestCommands=1</c>
/// 启动的 mongod 才支持;不支持时记为「未判定」。
/// </remarks>
[TestClass]
public class SalesDurabilityTests
{
    private const string OrderId = $"{TestReporter.PluginId}:order-1";

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    // ---- 离线 ----

    /// <summary>
    /// 上下文里每一个 <c>sales.</c> 开头的集合,以后新加的也算。别的集合照旧跟随服务端默认。
    /// </summary>
    [TestMethod]
    public async Task EveryLedgerCollection_WaitsForTheJournaledMajority()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddMongoContext<MarketDbContext>("mongodb://127.0.0.1:1/unused");
        await using ServiceProvider provider = services.BuildServiceProvider();
        MarketDbContext db = provider.GetRequiredService<MarketDbContext>();

        List<string> ledgers = [];
        foreach (System.Reflection.PropertyInfo property in typeof(MarketDbContext).GetProperties()
                     .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(IMongoCollection<>)))
        {
            object collection = property.GetValue(db)!;
            string name = Read<CollectionNamespace>(nameof(IMongoCollection<BsonDocument>.CollectionNamespace)).CollectionName;
            MongoCollectionSettings settings = Read<MongoCollectionSettings>(nameof(IMongoCollection<BsonDocument>.Settings));
            T Read<T>(string member) => (T)property.PropertyType.GetProperty(member)!.GetValue(collection)!;

            if (!name.StartsWith("sales.", StringComparison.Ordinal))
            {
                Assert.AreEqual(WriteConcern.Acknowledged, settings.WriteConcern, name);
                continue;
            }
            ledgers.Add(name);
            Assert.AreEqual("majority", settings.WriteConcern.W?.ToString(), name);
            Assert.IsTrue(settings.WriteConcern.Journal, name);
            Assert.AreEqual(TimeSpan.FromSeconds(5), settings.WriteConcern.WTimeout, name);
            Assert.AreEqual(ReadConcern.Majority, settings.ReadConcern, name);
            Assert.AreEqual(ReadPreference.Primary, settings.ReadPreference, name);
        }
        CollectionAssert.IsSubsetOf((string[])["sales.orders", "sales.rates", "sales.reporters", "sales.statements"], ledgers);
    }

    /// <summary>
    /// 只有服务器自己说是单机才放宽。「集群类型」在这里不可信:<c>directConnection=true</c> 时连着副本集它也是单机。
    /// </summary>
    [TestMethod]
    [DataRow(ClusterType.Standalone, new[] { ServerType.Standalone }, false)]
    [DataRow(ClusterType.Unknown, new[] { ServerType.Standalone }, false)]
    [DataRow(ClusterType.Standalone, new[] { ServerType.ReplicaSetPrimary }, true, DisplayName = "直连副本集的主节点")]
    [DataRow(ClusterType.Standalone, new[] { ServerType.ReplicaSetSecondary }, true)]
    [DataRow(ClusterType.Standalone, new[] { ServerType.Unknown }, true, DisplayName = "直连,还没连上")]
    [DataRow(ClusterType.Unknown, new[] { ServerType.Unknown }, true)]
    [DataRow(ClusterType.Unknown, new ServerType[0], true)]
    [DataRow(ClusterType.Sharded, new[] { ServerType.ShardRouter }, true)]
    [DataRow(ClusterType.ReplicaSet, new[] { ServerType.ReplicaSetPrimary, ServerType.ReplicaSetSecondary, ServerType.ReplicaSetArbiter }, true)]
    public void LedgerWriteConcern_IsRelaxedOnlyForARealStandalone(ClusterType cluster, ServerType[] servers, bool majority)
    {
        ClusterId id = new();
        ClusterDescription description = new(id, cluster == ClusterType.Standalone, null, cluster,
        [
            .. servers.Select((type, i) =>
            {
                DnsEndPoint endPoint = new("localhost", 27_017 + i);
                return new ServerDescription(new(id, endPoint), endPoint, type: type);
            })
        ]);

        WriteConcern concern = MarketDbContext.LedgerWriteConcern(description);

        Assert.IsTrue(concern.Journal);
        Assert.AreEqual(majority ? "majority" : "1", concern.W?.ToString());
        Assert.AreEqual(majority ? TimeSpan.FromSeconds(5) : null, concern.WTimeout);
    }

    /// <summary>等一等自己会好的才算「暂时不可用」;命令被拒、鉴权没过、配置不对是真出了错,不许说成「稍后再试」。</summary>
    [TestMethod]
    public void OnlyPassingTroubles_CountAsUnavailable()
    {
        ClusterId cluster = new();
        ConnectionId connection = new(new ServerId(cluster, new DnsEndPoint("localhost", 27_017)));
        BsonDocument command = new("update", "sales.orders");
        BsonDocument reply = new("ok", 0);
        Exception[] passing =
        [
            new TimeoutException(),
            new MongoConnectionException(connection, "连不上"),
            new MongoExecutionTimeoutException(connection, "超时"),
            new MongoNotPrimaryException(connection, command, reply),
            new MongoNodeIsRecoveringException(connection, command, reply)
        ];
        Exception[] real =
        [
            new MongoAuthenticationException(connection, "口令不对"),
            new MongoCommandException(connection, "命令不认识", command, reply),
            new MongoConfigurationException("配置不对"),
            new FormatException(),
            new InvalidOperationException()
        ];
        foreach (Exception ex in passing)
        {
            Assert.IsTrue(SalesLedgerUnavailableException.IsCause(ex), ex.GetType().Name);
        }
        foreach (Exception ex in real)
        {
            Assert.IsFalse(SalesLedgerUnavailableException.IsCause(ex), ex.GetType().Name);
        }
    }

    /// <summary>库连不上:503 重试,不是 500,更不是放弃。</summary>
    [TestMethod]
    public async Task UnreachableDatabase_IsRefusedWith503()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddMongoContext<MarketDbContext>("mongodb://127.0.0.1:1/unused",
            options => options.ClientSettings = settings => settings.ServerSelectionTimeout = TimeSpan.FromMilliseconds(200));
        await using ServiceProvider provider = services.BuildServiceProvider();
        using TestReporter reporter = new();

        AssertBusy(await SendAsync(provider.GetRequiredService<MarketDbContext>(), reporter, TestReporter.Paid()));
    }

    /// <summary>审核台的每一个写入,库连不上时都是 503,并且说清楚「可能已经写入」;读的也是 503,但不说那句。</summary>
    [TestMethod]
    public async Task Moderation_UnreachableDatabase_Is503()
    {
        await using SalesApiHost host = await SalesApiHost.StartAsync(null, Ct);
        using TestReporter reporter = new();
        (string Path, object Body)[] writes =
        [
            ($"{PluginRoot}/reporters", NewReporter(reporter)),
            ($"{PluginRoot}/reporters/0123456789abcdef/revoke", new { reason = "测试" }),
            ($"{PluginRoot}/rates", new { rateBps = 1_000 }),
            ($"{PluginRoot}/orders/void", new { orderRef = "order-1", reason = "测试" }),
            (StatementsRoot, new { period = "2026-01" }),
            ($"{StatementsRoot}/{TestReporter.PluginId}:2026-01:CNY/settle", new { paymentRef = "PAY-1" })
        ];
        foreach ((string path, object body) in writes)
        {
            await UnsureAsync(host, path, body);
        }
        foreach (string path in (string[])[$"{PluginRoot}/reporters", $"{PluginRoot}/rates", StatementsRoot])
        {
            JsonElement json = await host.ExpectAsync(HttpStatusCode.ServiceUnavailable, SalesApiHost.Moderator, HttpMethod.Get, path, Ct);
            Assert.DoesNotContain("写入", json.GetProperty("error").GetString()!);
        }
    }

    /// <summary>归属人的每一个查询,库连不上时也是 503 —— 连「这个插件是谁的」都查不出来时就该拦下,不能漏成 500。</summary>
    [TestMethod]
    public async Task Owner_UnreachableDatabase_Is503()
    {
        await using SalesApiHost host = await SalesApiHost.StartAsync(null, Ct);
        foreach (string path in (string[])["summary", "orders", "statements", $"statements/{TestReporter.PluginId}:2026-01:CNY"])
        {
            JsonElement json = await host.ExpectAsync(HttpStatusCode.ServiceUnavailable, SalesApiHost.Owner, HttpMethod.Get,
                $"/api/plugins/{TestReporter.PluginId}/sales/{path}", Ct);
            SalesJson.AssertFields(json, "error", "code");
            Assert.AreEqual("ledger_busy", json.GetProperty("code").GetString());
            Assert.DoesNotContain("写入", json.GetProperty("error").GetString()!);
        }
    }

    // ---- 真 Mongo ----

    /// <summary>
    /// 光看设置不够:确认真正发出去的每一条命令都带着。副本集上要多数 + 落日志;
    /// 单机上「多数」会让服务端忽略 journal,所以必须换成 w:1 + 落日志。
    /// 直连(<c>directConnection=true</c>)一台副本集成员时也一样是多数:别人的连接串常带着它。
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EveryCommandOnTheLedger_CarriesTheConcern(bool direct)
    {
        ConcurrentQueue<BsonDocument> commands = [];
        await using SalesMongoFixture mongo = SalesMongoFixture.Open(settings =>
        {
            if (direct)
            {
                if (settings.Servers.Count() > 1)
                {
                    Assert.Inconclusive("连接串里不止一台,直连不了。");
                }
                settings.ReplicaSetName = null;
                settings.DirectConnection = true;
            }
            settings.ClusterConfigurator = cluster =>
                cluster.Subscribe<CommandStartedEvent>(e => commands.Enqueue((BsonDocument)e.Command.DeepClone()));
        });
        using TestReporter reporter = new();
        await PrepareAsync(mongo, reporter);

        Assert.AreEqual(SalesReportCode.Recorded, (await SendAsync(mongo.Db, reporter, TestReporter.Paid())).Code);
        Assert.AreEqual(SalesReportCode.Recorded, (await SendAsync(mongo.Db, reporter, TestReporter.Refunded())).Code);
        Assert.AreEqual(SalesReportCode.Duplicate, (await SendAsync(mongo.Db, reporter, TestReporter.Refunded())).Code);

        // 问服务器本人,不问驱动:驱动怎么看正是要测的东西。
        BsonDocument hello = await mongo.Db.Database.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: Ct);
        bool standalone = !hello.Contains("setName");
        int inserts = 0, updates = 0, finds = 0;
        foreach (BsonDocument command in commands)
        {
            switch (command.GetElement(0).Name)
            {
                case "insert" when command["insert"] == "sales.orders":
                    inserts++;
                    AssertDurable(command);
                    break;
                case "update" when command["update"] == "sales.orders":
                    updates++;
                    AssertDurable(command);
                    break;
                case "find" when command["find"].AsString.StartsWith("sales.", StringComparison.Ordinal):
                    finds++;
                    Assert.AreEqual("majority", command["readConcern"]["level"].AsString, command.ToJson());
                    break;
            }
        }
        Assert.AreEqual(1, inserts);
        Assert.AreEqual(2, updates, "一次退款,一次应答「重复」之前的确认");
        Assert.IsGreaterThan(0, finds);

        void AssertDurable(BsonDocument command)
        {
            BsonDocument concern = command["writeConcern"].AsBsonDocument;
            Assert.AreEqual(standalone ? new BsonInt32(1) : new BsonString("majority"), concern["w"], command.ToJson());
            Assert.IsTrue(concern["j"].AsBoolean, command.ToJson());
            if (!standalone)
            {
                Assert.AreEqual(5_000, concern["wtimeout"].ToInt32(), command.ToJson());
            }
        }
    }

    /// <summary>确认这一步什么也不许改,订单不在了要报出来。</summary>
    [TestMethod]
    public async Task Confirm_ChangesNothing()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        using TestReporter reporter = new();
        await PrepareAsync(mongo, reporter);
        await SendAsync(mongo.Db, reporter, TestReporter.Paid());
        SalesLedgerStore store = new(mongo.Db);
        string before = await RawOrderAsync(mongo);

        await store.ConfirmAsync(OrderId, Ct);

        Assert.AreEqual(before, await RawOrderAsync(mongo));
        await Assert.ThrowsExactlyAsync<SalesLedgerUnavailableException>(() => store.ConfirmAsync($"{TestReporter.PluginId}:nope", Ct));
        Assert.AreEqual(1, await mongo.Db.SalesOrders.CountDocumentsAsync(_ => true, cancellationToken: Ct), "不许顺手建出一张来");
    }

    /// <summary>
    /// 故障点:销售写进去了,但没能确认落稳 → 503;重试撞上自己,「重复」也确认不了 → 还是 503;都好了才 200。
    /// </summary>
    [TestMethod]
    public async Task Sale_WrittenButNotDurable_Is503_UntilItIs()
    {
        await using SalesMongoFixture mongo = OpenWithFailPoints();
        using TestReporter reporter = new();
        await PrepareAsync(mongo, reporter);

        await FailOnceAsync(mongo, "insert");
        AssertBusy(await SendAsync(mongo.Db, reporter, TestReporter.Paid()));
        // 这里绕开账本的「只读多数」看主节点上有没有:副本集上此刻可能还没过半。
        Assert.IsNotNull(await RawOrderAsync(mongo), "前提:其实已经写进去了");

        await FailOnceAsync(mongo, "update");
        AssertBusy(await SendAsync(mongo.Db, reporter, TestReporter.Paid()));

        Assert.AreEqual(SalesReportCode.Duplicate, (await SendAsync(mongo.Db, reporter, TestReporter.Paid())).Code);
        Assert.HasCount(1, (await mongo.Db.SalesOrders.Find(_ => true).SingleAsync(Ct)).Lines);
    }

    /// <summary>故障点:退款同理,而且不能退两次。</summary>
    [TestMethod]
    public async Task Refund_WrittenButNotDurable_Is503_UntilItIs()
    {
        await using SalesMongoFixture mongo = OpenWithFailPoints();
        using TestReporter reporter = new();
        await PrepareAsync(mongo, reporter);
        await SendAsync(mongo.Db, reporter, TestReporter.Paid());

        await FailOnceAsync(mongo, "update");
        AssertBusy(await SendAsync(mongo.Db, reporter, TestReporter.Refunded(amountMinor: 1_000)));
        await FailOnceAsync(mongo, "update");
        AssertBusy(await SendAsync(mongo.Db, reporter, TestReporter.Refunded(amountMinor: 1_000)));
        Assert.AreEqual(SalesReportCode.Duplicate, (await SendAsync(mongo.Db, reporter, TestReporter.Refunded(amountMinor: 1_000))).Code);

        SalesOrder order = await mongo.Db.SalesOrders.Find(_ => true).SingleAsync(Ct);
        Assert.HasCount(2, order.Lines);
        Assert.AreEqual(1_000, order.RefundedMinor);
    }

    /// <summary>故障点:审核员的写入没能确认落稳 → 503,不说成功;重做一次不会重复,第一次写进去的也不会被盖掉。</summary>
    [TestMethod]
    public async Task Moderation_WrittenButNotDurable_Is503_AndRetryingIsSafe()
    {
        await using SalesMongoFixture mongo = OpenWithFailPoints();
        using TestReporter registered = new();
        await PrepareAsync(mongo, registered);
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);

        // 设比例。
        object rate = new { rateBps = 1_000, effectiveFrom = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() };
        await FailOnceAsync(mongo, "insert");
        await UnsureAsync(host, $"{PluginRoot}/rates", rate);
        await RefusedAsync($"{PluginRoot}/rates", rate);
        Assert.AreEqual(1, await mongo.Db.SalesRates.CountDocumentsAsync(r => r.RateBps == 1_000, cancellationToken: Ct));

        // 登记公钥。
        using TestReporter reporter = new();
        await FailOnceAsync(mongo, "insert");
        await UnsureAsync(host, $"{PluginRoot}/reporters", NewReporter(reporter));
        await RefusedAsync($"{PluginRoot}/reporters", NewReporter(reporter));
        Assert.AreEqual(2, await mongo.Db.SalesReporters.CountDocumentsAsync(_ => true, cancellationToken: Ct));

        // 吊销。
        string revoke = $"{PluginRoot}/reporters/{reporter.Key.KeyId}/revoke";
        await FailOnceAsync(mongo, "update");
        await UnsureAsync(host, revoke, new { reason = "第一次" });
        await RefusedAsync(revoke, new { reason = "第二次" });
        Assert.AreEqual("第一次", (await mongo.Db.SalesReporters.Find(r => r.Id == reporter.Key.KeyId).SingleAsync(Ct)).RevokeReason);

        // 作废。
        await mongo.Db.SalesOrders.InsertOneAsync(SalesTestOrders.Paid("order-1"), cancellationToken: Ct);
        await FailOnceAsync(mongo, "update");
        await UnsureAsync(host, $"{PluginRoot}/orders/void", new { orderRef = "order-1", reason = "第一次" });
        await RefusedAsync($"{PluginRoot}/orders/void", new { orderRef = "order-1", reason = "第二次" });
        Assert.AreEqual("第一次", (await mongo.Db.SalesOrders.Find(_ => true).SingleAsync(Ct)).VoidReason);

        Task RefusedAsync(string path, object body) =>
            host.ExpectAsync(HttpStatusCode.Conflict, SalesApiHost.Moderator, HttpMethod.Post, path, Ct, body);
    }

    /// <summary>故障点:出单的每一步、标已结,没能确认落稳 → 503;原样重做就能接上,不会出两张、也不会结两次。</summary>
    [TestMethod]
    public async Task Statement_WrittenButNotDurable_Is503_AndRetryingIsSafe()
    {
        await using SalesMongoFixture mongo = OpenWithFailPoints();
        using TestReporter reporter = new();
        await PrepareAsync(mongo, reporter);
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);
        await mongo.Db.SalesOrders.InsertOneAsync(
            SalesTestOrders.Paid("order-1", postedAt: new DateTime(2026, 1, 10, 8, 0, 0, DateTimeKind.Utc)), cancellationToken: Ct);
        object period = new { period = "2026-01" };
        string settle = $"{StatementsRoot}/{TestReporter.PluginId}:2026-01:CNY/settle";

        await FailOnceAsync(mongo, "insert");
        await UnsureAsync(host, StatementsRoot, period);
        Assert.AreEqual(SalesStatementStatus.Building, (await StatementAsync()).Status, "前提:断在建单那一步");
        await FailOnceAsync(mongo, "update");
        await UnsureAsync(host, StatementsRoot, period);
        Assert.AreEqual(SalesStatementStatus.Building, (await StatementAsync()).Status, "前提:断在盖章那一步");
        await FailAsync(mongo, new BsonDocument("skip", 1), ["update"]);
        await UnsureAsync(host, StatementsRoot, period);
        await FailAsync(mongo, "off", ["update"]);
        Assert.AreEqual(SalesStatementStatus.Issued, (await StatementAsync()).Status, "前提:断在写合计那一步");

        JsonElement issued = await host.ExpectAsync(HttpStatusCode.OK, SalesApiHost.Moderator, HttpMethod.Post, StatementsRoot, Ct, period);
        Assert.AreEqual(0, issued.GetProperty("failures").GetArrayLength());
        Assert.AreEqual(100, issued.GetProperty("statements").EnumerateArray().Single().GetProperty("commissionMinor").GetInt64());

        await FailOnceAsync(mongo, "update");
        await UnsureAsync(host, settle, new { paymentRef = "PAY-1" });
        JsonElement again = await host.ExpectAsync(HttpStatusCode.Conflict, SalesApiHost.Moderator, HttpMethod.Post, settle, Ct, new { paymentRef = "PAY-2" });
        Assert.AreEqual("statement_already_settled", again.GetProperty("code").GetString());
        Assert.AreEqual("PAY-1", (await StatementAsync()).PaymentRef);

        async Task<SalesStatement> StatementAsync()
        {
            await CatchUpAsync(mongo);
            return await mongo.Db.SalesStatements.Find(_ => true).SingleAsync(Ct);
        }
    }

    /// <summary>
    /// 故障点:登记公钥没能确认落稳时,「插完再数」那一步照样要走 —— 正赶上别人同时登记,超出上限的照样撤回。
    /// 连撤回也没能确认,就要留下日志,不能悄悄过去。
    /// </summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task AddReporter_NotDurable_StillRecounts(bool rival, bool withdrawalFailsToo)
    {
        using TestReporter rivalKey = new();
        Action? onInsert = null;
        await using SalesMongoFixture mongo = OpenWithFailPoints(cluster => cluster.Subscribe<CommandStartedEvent>(started =>
        {
            if (started.CommandName == "insert" && started.Command["insert"] == "sales.reporters")
            {
                Interlocked.Exchange(ref onInsert, null)?.Invoke();
            }
        }));
        using TestReporter registered = new();
        await PrepareAsync(mongo, registered);
        for (int i = 0; i < 2; i++)
        {
            using TestReporter another = new();
            await mongo.Db.SalesReporters.InsertOneAsync(another.Registration(), cancellationToken: Ct);
        }
        // 抢先的那一把走另一条连接,不碰故障点。
        using MongoClient rivalClient = new(Environment.GetEnvironmentVariable(SalesMongoFixture.EnvironmentVariable));
        IMongoCollection<BsonDocument> rivals = rivalClient.GetDatabase(mongo.Db.Database.DatabaseNamespace.DatabaseName)
                                                           .GetCollection<BsonDocument>("sales.reporters");
        SalesLogCapture<SalesAudit> log = new();
        SalesAdminService admin = new(mongo.Db, new SalesLedgerStore(mongo.Db), new SalesQueryStore(mongo.Db), TimeProvider.System, log);
        using TestReporter reporter = new();
        await FailAsync(mongo, Times(withdrawalFailsToo ? 2 : 1), ["insert", "delete"]);
        onInsert = rival ? () => rivals.InsertOne(rivalKey.Registration().ToBsonDocument(), cancellationToken: CancellationToken.None) : null;

        Task<SalesAdminResult<SalesReporter>> AddAsync() =>
            admin.AddReporterAsync(TestReporter.PluginId, "收款服务器", NewReporterPem(reporter), "sub-mod", Ct);
        if (rival && !withdrawalFailsToo)
        {
            Assert.AreEqual(409, (await AddAsync()).StatusCode);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<SalesLedgerUnavailableException>(AddAsync);
            StringAssert.Contains(log.Text, reporter.Key.KeyId);
            StringAssert.Contains(log.Text, withdrawalFailsToo ? "没能复核数量" : "没能确认");
        }
        await CatchUpAsync(mongo);
        Assert.AreEqual(4, await mongo.Db.SalesReporters.CountDocumentsAsync(r => r.Status == SalesReporterStatus.Active, cancellationToken: Ct));
    }

    /// <summary>
    /// 故障点:撤回只许撤自己写进去的。别人抢先登记了同一把钥,自己这次撞了主键、又没能确认落稳,而数量恰好超了 ——
    /// 这时按指纹去删,删掉的是别人那条。
    /// </summary>
    [TestMethod]
    public async Task AddReporter_WithdrawsOnlyItsOwn()
    {
        using TestReporter reporter = new();
        using TestReporter other = new();
        Action? onInsert = null;
        await using SalesMongoFixture mongo = OpenWithFailPoints(cluster => cluster.Subscribe<CommandStartedEvent>(started =>
        {
            if (started.CommandName == "insert" && started.Command["insert"] == "sales.reporters")
            {
                Interlocked.Exchange(ref onInsert, null)?.Invoke();
            }
        }));
        using TestReporter registered = new();
        await PrepareAsync(mongo, registered);
        for (int i = 0; i < 2; i++)
        {
            using TestReporter another = new();
            await mongo.Db.SalesReporters.InsertOneAsync(another.Registration(), cancellationToken: Ct);
        }
        using MongoClient rivalClient = new(Environment.GetEnvironmentVariable(SalesMongoFixture.EnvironmentVariable));
        IMongoCollection<BsonDocument> rivals = rivalClient.GetDatabase(mongo.Db.Database.DatabaseNamespace.DatabaseName)
                                                           .GetCollection<BsonDocument>("sales.reporters");
        await FailOnceAsync(mongo, "insert");
        onInsert = () => rivals.InsertMany([reporter.Registration().ToBsonDocument(), other.Registration().ToBsonDocument()]);
        SalesAdminService admin = new(mongo.Db, new SalesLedgerStore(mongo.Db), new SalesQueryStore(mongo.Db), TimeProvider.System,
            NullLogger<SalesAudit>.Instance);

        SalesAdminResult<SalesReporter> result =
            await admin.AddReporterAsync(TestReporter.PluginId, "收款服务器", NewReporterPem(reporter), "sub-mod-2", Ct);

        Assert.AreEqual(409, result.StatusCode);
        Assert.AreEqual(5, await mongo.Db.SalesReporters.CountDocumentsAsync(_ => true, cancellationToken: Ct));
        Assert.AreEqual(1, await mongo.Db.SalesReporters.CountDocumentsAsync(r => r.Id == reporter.Key.KeyId, cancellationToken: Ct));
    }

    /// <summary>故障点:主节点换了 → 503;命令本身被拒 → 500,不许哄人「稍后再试」。上报那头两种都是 503:反正都要留着重试。</summary>
    [TestMethod]
    [DataRow(10_107, HttpStatusCode.ServiceUnavailable, DisplayName = "主节点换了")]
    [DataRow(11_600, HttpStatusCode.ServiceUnavailable, DisplayName = "正在关机")]
    [DataRow(13, HttpStatusCode.InternalServerError, DisplayName = "没有权限")]
    [DataRow(2, HttpStatusCode.InternalServerError, DisplayName = "命令写错")]
    public async Task Moderation_OnlyPassingTroubles_Are503(int errorCode, HttpStatusCode expected)
    {
        await using SalesMongoFixture mongo = OpenWithFailPoints();
        using TestReporter reporter = new();
        await PrepareAsync(mongo, reporter);
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);
        await mongo.Db.SalesOrders.InsertOneAsync(SalesTestOrders.Paid("order-1"), cancellationToken: Ct);

        // 副本集上驱动会自己重试一次,所以多失败几次。
        await FailAsync(mongo, Times(4), ["update"], new("errorCode", errorCode));
        using (HttpResponseMessage response = await host.SendAsync(
                   SalesApiHost.Moderator, HttpMethod.Post, $"{PluginRoot}/orders/void", Ct, new { orderRef = "order-1", reason = "测试" }))
        {
            Assert.AreEqual(expected, response.StatusCode);
        }
        await FailAsync(mongo, "off", ["update"]);
        Assert.IsNull((await mongo.Db.SalesOrders.Find(_ => true).SingleAsync(Ct)).VoidedAt);

        await FailAsync(mongo, Times(4), ["insert"], new("errorCode", errorCode));
        AssertBusy(await SendAsync(mongo.Db, reporter, TestReporter.Paid("order-2")));
        await FailAsync(mongo, "off", ["insert"]);
    }

    // ---- 工具 ----

    private const string PluginRoot = $"/api/moderation/sales/plugins/{TestReporter.PluginId}";
    private const string StatementsRoot = "/api/moderation/sales/statements";

    private static string NewReporterPem(TestReporter reporter) =>
        System.Security.Cryptography.PemEncoding.WriteString("PUBLIC KEY", Convert.FromBase64String(reporter.Key.PublicKeySpki));

    private static object NewReporter(TestReporter reporter) => new { label = "收款服务器", publicKeyPem = NewReporterPem(reporter) };

    /// <summary>以审核员的身份写一次,结果必须是「没能确认」:503,说清楚可能已经写入。</summary>
    private async Task UnsureAsync(SalesApiHost host, string path, object body)
    {
        JsonElement json = await host.ExpectAsync(HttpStatusCode.ServiceUnavailable, SalesApiHost.Moderator, HttpMethod.Post, path, Ct, body);
        SalesJson.AssertFields(json, "error", "code");
        Assert.AreEqual("ledger_busy", json.GetProperty("code").GetString());
        StringAssert.Contains(json.GetProperty("error").GetString(), "可能已经写入");
        StringAssert.Contains(json.GetProperty("error").GetString(), "刷新后再看");
    }

    private Task SetRateAsync(SalesMongoFixture mongo)
    {
        DateTime at = DateTime.UtcNow.AddDays(-1);
        return mongo.Db.SalesRates.InsertOneAsync(new()
        {
            Id = SalesRate.MakeId(TestReporter.PluginId, at),
            PluginId = TestReporter.PluginId,
            EffectiveFrom = at,
            SetAt = at,
            SetBySubject = "sub-mod"
        }, cancellationToken: Ct);
    }

    // 故障点是整台服务器共享的,用应用名圈定只影响自己这条连接。
    private static readonly string FailPointApp = $"market-sales-test-{Guid.NewGuid():N}";

    private static SalesMongoFixture OpenWithFailPoints(Action<MongoDB.Driver.Core.Configuration.ClusterBuilder>? configure = null) =>
        SalesMongoFixture.Open(settings =>
        {
            settings.ApplicationName = FailPointApp;
            // 模拟「主节点换了」之后驱动要等下一次心跳才肯再用这台服务器,默认十秒一次,太久。
            settings.HeartbeatInterval = TimeSpan.FromSeconds(1);
            settings.ClusterConfigurator = configure;
        });

    private static readonly BsonDocument NotDurable = new("writeConcernError", new BsonDocument
    {
        { "code", 64 }, { "codeName", "WriteConcernFailed" }, { "errmsg", "waiting for replication timed out" }
    });

    private Task FailOnceAsync(SalesMongoFixture mongo, string command) => FailAsync(mongo, Times(1), [command]);

    /// <summary>
    /// 故障点只是谎报没落稳,并不真的等。副本集上这时「只读多数」还可能看不到刚写的,等它追上再核对。
    /// </summary>
    private Task CatchUpAsync(SalesMongoFixture mongo) =>
        mongo.Db.Database.GetCollection<BsonDocument>("probe").WithWriteConcern(WriteConcern.WMajority).InsertOneAsync([], cancellationToken: Ct);

    private static BsonDocument Times(int count) => new("times", count);

    /// <param name="mongo">库。</param>
    /// <param name="mode">什么时候失败:<c>times</c> = 接下来几次;<c>skip</c> = 放过几次之后一直失败;<c>off</c> = 关掉。</param>
    /// <param name="commands">哪几种命令。</param>
    /// <param name="failure">怎么失败;不给就是「写进去了,但没能确认落稳」。</param>
    private async Task FailAsync(SalesMongoFixture mongo, BsonValue mode, string[] commands, BsonDocument? failure = null)
    {
        try
        {
            await mongo.Db.Client.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "configureFailPoint", "failCommand" },
                { "mode", mode },
                {
                    "data", new BsonDocument
                    {
                        { "failCommands", new BsonArray(commands) },
                        { "appName", FailPointApp }
                    }.Merge(failure ?? NotDurable)
                }
            }, cancellationToken: Ct);
        }
        catch (MongoCommandException ex) when (ex.CodeName == "CommandNotFound")
        {
            Assert.Inconclusive("这台 Mongo 没开 enableTestCommands,模拟不了写关注失败。");
        }
    }

    private async Task PrepareAsync(SalesMongoFixture mongo, TestReporter reporter)
    {
        await mongo.Db.Plugins.InsertOneAsync(
            new() { Id = TestReporter.PluginId, OwnerSubject = "sub-owner", DisplayName = "Sample" }, cancellationToken: Ct);
        await mongo.Db.SalesReporters.InsertOneAsync(reporter.Registration(), cancellationToken: Ct);
        await SetRateAsync(mongo);
    }

    private Task<SalesReportResult> SendAsync(MarketDbContext db, TestReporter reporter, byte[] body)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return new SalesReportService(
                new SalesLedgerStore(db),
                Microsoft.Extensions.Options.Options.Create(new SalesOptions { Enabled = true }),
                NullLogger<SalesReportService>.Instance)
            .HandleAsync(TestReporter.PluginId, reporter.Credentials(body, now), body, now, Ct);
    }

    private async Task<string> RawOrderAsync(SalesMongoFixture mongo) =>
        (await mongo.Db.Database.GetCollection<BsonDocument>("sales.orders").Find(_ => true).SingleAsync(Ct)).ToJson();

    private static void AssertBusy(SalesReportResult result)
    {
        Assert.AreEqual(SalesReportCode.LedgerBusy, result.Code);
        Assert.AreEqual(503, result.StatusCode);
        Assert.IsTrue(result.Retryable);
    }
}
