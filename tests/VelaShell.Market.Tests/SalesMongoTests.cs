using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// 销售分成四个模型在真 Mongo 上的写读往返与索引。需要 <c>MARKET_TEST_MONGO</c>,见 <see cref="SalesMongoFixture" />。
///
/// 往返要在真库上做,而不只是序列化成 BsonDocument:主键的生成与 <c>_id</c> 冲突只有写进库才看得到。
/// </summary>
[TestClass]
public class SalesMongoTests
{
    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    private static readonly DateTime Posted = new(2026, 1, 31, 23, 59, 59, 123, DateTimeKind.Utc);

    [TestMethod]
    public async Task Order_RoundTrips()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        SalesOrder order = SalesSamples.Order();
        await mongo.Db.SalesOrders.InsertOneAsync(order, cancellationToken: Ct);

        BsonDocument stored = await RawAsync(mongo, "sales.orders");
        Assert.AreEqual(BsonType.String, stored["_id"].BsonType, "主键必须按字符串存");
        Assert.AreEqual("acme.snippets:ORD-1", stored["_id"].AsString);

        SalesOrder back = await mongo.Db.SalesOrders.Find(o => o.Id == order.Id).SingleAsync(Ct);
        Assert.AreEqual(order.ToJson(), back.ToJson(), "写进去与读出来的文档应当逐字段相同");
        Assert.HasCount(2, back.Lines);
        Assert.AreEqual(Posted, back.Lines[0].PostedAt);
        Assert.AreEqual(DateTimeKind.Utc, back.Lines[0].PostedAt.Kind, "时间读出来必须是 UTC,否则账期边界会错开时区那几个小时");
        Assert.AreEqual(DateTimeKind.Utc, back.CreatedAt.Kind);
        Assert.AreEqual(DateTimeKind.Utc, back.VoidedAt!.Value.Kind);
        Assert.AreEqual("acme.snippets:2026-01:USD", back.Lines[0].StatementId);
        Assert.IsNull(back.Lines[1].StatementId);
    }

    [TestMethod]
    public async Task Order_SameBusinessKey_CollidesOnPrimaryKey()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        await mongo.Db.SalesOrders.InsertOneAsync(SalesSamples.Order(), cancellationToken: Ct);

        MongoWriteException error = await Assert.ThrowsExactlyAsync<MongoWriteException>(() =>
            mongo.Db.SalesOrders.InsertOneAsync(SalesSamples.Order(), cancellationToken: Ct));
        Assert.AreEqual(ServerErrorCategory.DuplicateKey, error.WriteError.Category);
    }

    [TestMethod]
    public async Task Rate_RoundTrips()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        SalesRate rate = SalesSamples.Rate();
        await mongo.Db.SalesRates.InsertOneAsync(rate, cancellationToken: Ct);

        BsonDocument stored = await RawAsync(mongo, "sales.rates");
        Assert.AreEqual(BsonType.String, stored["_id"].BsonType);
        Assert.AreEqual("acme.snippets:1769903999", stored["_id"].AsString);

        SalesRate back = await mongo.Db.SalesRates.Find(r => r.Id == rate.Id).SingleAsync(Ct);
        Assert.AreEqual(rate.ToJson(), back.ToJson());
        Assert.AreEqual(Posted, back.EffectiveFrom);
        Assert.AreEqual(DateTimeKind.Utc, back.EffectiveFrom.Kind);
    }

    [TestMethod]
    public async Task Reporter_RoundTrips()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        SalesReporter reporter = SalesSamples.Reporter();
        await mongo.Db.SalesReporters.InsertOneAsync(reporter, cancellationToken: Ct);

        BsonDocument stored = await RawAsync(mongo, "sales.reporters");
        Assert.AreEqual(BsonType.String, stored["_id"].BsonType);
        Assert.AreEqual("0123456789abcdef", stored["_id"].AsString);
        Assert.AreEqual("active", stored["status"].AsString);

        SalesReporter back = await mongo.Db.SalesReporters.Find(r => r.Id == reporter.Id).SingleAsync(Ct);
        Assert.AreEqual(reporter.ToJson(), back.ToJson());
        Assert.AreEqual(DateTimeKind.Utc, back.AddedAt.Kind);
        Assert.AreEqual(DateTimeKind.Utc, back.RevokedAt!.Value.Kind);
    }

    [TestMethod]
    public async Task Statement_RoundTrips()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        SalesStatement statement = SalesSamples.Statement();
        await mongo.Db.SalesStatements.InsertOneAsync(statement, cancellationToken: Ct);

        BsonDocument stored = await RawAsync(mongo, "sales.statements");
        Assert.AreEqual(BsonType.String, stored["_id"].BsonType);
        Assert.AreEqual("acme.snippets:2026-01:USD", stored["_id"].AsString);

        SalesStatement back = await mongo.Db.SalesStatements.Find(s => s.Id == statement.Id).SingleAsync(Ct);
        Assert.AreEqual(statement.ToJson(), back.ToJson());
        Assert.AreEqual(-250, back.CommissionMinor, "净额可以是负数");
        Assert.AreEqual(DateTimeKind.Utc, back.PeriodEnd.Kind);
        Assert.AreEqual(DateTimeKind.Utc, back.SettledAt!.Value.Kind);
    }

    /// <summary>没进结算单的行查得到 —— 出单靠的就是这个条件;空值在库里怎么存(存 null 还是不存)不该影响它。</summary>
    [TestMethod]
    public async Task OpenLines_AreFoundByNullStatementId()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        SalesOrder open = SalesSamples.Order();
        SalesOrder closed = SalesSamples.Order();
        closed.Id = SalesOrder.MakeId(closed.PluginId, "ORD-2");
        closed.OrderRef = "ORD-2";
        closed.Lines.RemoveAt(1);
        await mongo.Db.SalesOrders.InsertManyAsync([open, closed], cancellationToken: Ct);

        List<SalesOrder> found = await mongo.Db.SalesOrders.Find(o => o.Lines.Any(l => l.StatementId == null)).ToListAsync(Ct);

        Assert.ContainsSingle(found);
        Assert.AreEqual(open.Id, found[0].Id);
    }

    [TestMethod]
    public async Task Indexes_AreCreatedAsNonUnique()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        SalesIndexInitializer initializer = new(mongo.Db, NullLogger<SalesIndexInitializer>.Instance);
        await initializer.StartAsync(Ct);
        // 每次启动都会跑一遍,重复建必须没有副作用。
        await initializer.StartAsync(Ct);

        Dictionary<string, BsonDocument> indexes = [];
        foreach (string collection in (string[])["sales.orders", "sales.rates", "sales.reporters", "sales.statements"])
        {
            using IAsyncCursor<BsonDocument> cursor = await mongo.Db.Database.GetCollection<BsonDocument>(collection).Indexes.ListAsync(Ct);
            foreach (BsonDocument index in await cursor.ToListAsync(Ct))
            {
                if (index["name"].AsString != "_id_")
                {
                    indexes.Add(index["name"].AsString, index);
                }
            }
        }

        Assert.AreEqual("""{ "pluginId" : 1, "createdAt" : -1 }""", indexes["ix_sales_plugin_created"]["key"].ToString());
        Assert.AreEqual("""{ "pluginId" : 1, "lines.statementId" : 1 }""", indexes["ix_sales_open"]["key"].ToString());
        Assert.AreEqual("""{ "pluginId" : 1 }""", indexes["ix_reporter_plugin"]["key"].ToString());
        Assert.AreEqual("""{ "pluginId" : 1, "period" : -1 }""", indexes["ix_statement_plugin"]["key"].ToString());
        Assert.AreEqual("""{ "status" : 1, "period" : 1 }""", indexes["ix_statement_status"]["key"].ToString());
        Assert.HasCount(5, indexes);
        Assert.IsFalse(indexes.Values.Any(i => i.Contains("unique")), "唯一性全在 _id 上,不该有唯一索引");
    }

    private async Task<BsonDocument> RawAsync(SalesMongoFixture mongo, string collection) =>
        await mongo.Db.Database.GetCollection<BsonDocument>(collection).Find(new BsonDocument()).SingleAsync(Ct);
}
