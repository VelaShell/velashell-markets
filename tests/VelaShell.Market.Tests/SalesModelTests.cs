using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using VelaShell.Market.Api.Endpoints;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary>四个模型都填满的样本:往返用例靠它保证「每个字段都真的写了进去」。</summary>
internal static class SalesSamples
{
    private static readonly DateTime Posted = new(2026, 1, 31, 23, 59, 59, 123, DateTimeKind.Utc);

    public static SalesOrder Order() =>
        new()
        {
            Id = SalesOrder.MakeId("acme.snippets", "ORD-1"),
            PluginId = "acme.snippets",
            OrderRef = "ORD-1",
            Currency = "USD",
            GrossMinor = 5_000_000_000,
            RateBps = 1234,
            CommissionMinor = 617_000_000,
            RefundedMinor = 1_000,
            RefundedCommissionMinor = 123,
            Sku = "pro-yearly",
            CreatedAt = Posted,
            VoidedAt = Posted.AddHours(1),
            VoidedBySubject = "sub-mod",
            VoidReason = "测试",
            Lines =
            [
                new()
                {
                    Key = SalesLine.SaleKey,
                    Kind = SalesLineKind.Sale,
                    AmountMinor = 5_000_000_000,
                    CommissionMinor = 617_000_000,
                    OccurredAt = Posted.AddSeconds(-5),
                    PostedAt = Posted,
                    KeyId = "0123456789abcdef",
                    EventId = "evt-1",
                    StatementId = SalesStatement.MakeId("acme.snippets", "2026-01", "USD")
                },
                new()
                {
                    Key = SalesLine.RefundKey("R-1"),
                    Kind = SalesLineKind.Refund,
                    AmountMinor = -1_000,
                    CommissionMinor = -123,
                    OccurredAt = Posted.AddMinutes(1),
                    PostedAt = Posted.AddMinutes(2),
                    KeyId = "0123456789abcdef",
                    EventId = "evt-2"
                }
            ]
        };

    public static SalesRate Rate() =>
        new()
        {
            Id = SalesRate.MakeId("acme.snippets", Posted),
            PluginId = "acme.snippets",
            RateBps = 1234,
            EffectiveFrom = Posted,
            SetAt = Posted.AddDays(-1),
            SetBySubject = "sub-mod",
            Note = "测试"
        };

    public static SalesReporter Reporter() =>
        new()
        {
            Id = "0123456789abcdef",
            PluginId = "acme.snippets",
            PublicKeySpki = "AAAA",
            Label = "收款服务器",
            Status = SalesReporterStatus.Active,
            AddedAt = Posted,
            AddedBySubject = "sub-mod",
            RevokedAt = Posted.AddDays(1),
            RevokedBySubject = "sub-mod",
            RevokeReason = "测试"
        };

    public static SalesStatement Statement() =>
        new()
        {
            Id = SalesStatement.MakeId("acme.snippets", "2026-01", "USD"),
            PluginId = "acme.snippets",
            Period = "2026-01",
            Currency = "USD",
            PeriodEnd = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
            Status = SalesStatementStatus.Settled,
            OwnerSubject = "sub-owner",
            OwnerName = "Owner",
            SaleCount = 1,
            RefundCount = 2,
            GrossMinor = 1_000,
            RefundedMinor = 2_000,
            CommissionMinor = -250,
            CreatedAt = Posted.AddDays(2),
            CreatedBySubject = "sub-mod",
            IssuedAt = Posted.AddDays(2),
            IssuedBySubject = "sub-mod",
            SettledAt = Posted.AddDays(3),
            SettledBySubject = "sub-mod",
            PaymentRef = "PAY-1",
            SettleNote = "测试"
        };
}

/// <summary>销售分成的模型、默认配置与总开关。全部离线。</summary>
[TestClass]
public class SalesModelTests
{
    /// <summary>
    /// 子文档里一旦出现叫 <c>Id</c> 的 string 成员,EasilyNET 的约定会把它当 ObjectId 存,写库即崩
    /// (见 <see cref="TrustedPublisher.PublisherId" />)。这里守住账行,以及其余 xxxId 成员确实按字符串存。
    /// </summary>
    [TestMethod]
    public void IdLikeFields_AreStoredAsStrings()
    {
        Assert.IsNull(typeof(SalesLine).GetProperty("Id"), "子文档不许有叫 Id 的成员");

        BsonDocument order = SalesSamples.Order().ToBsonDocument();
        Assert.AreEqual(BsonType.String, order["_id"].BsonType);
        Assert.AreEqual(BsonType.String, order["pluginId"].BsonType);
        BsonDocument line = order["lines"][0].AsBsonDocument;
        foreach (string field in (string[])["key", "kind", "keyId", "eventId", "statementId"])
        {
            Assert.AreEqual(BsonType.String, line[field].BsonType, field);
        }
        Assert.AreEqual(BsonType.Int64, order["grossMinor"].BsonType, "金额必须是 64 位整数");
        Assert.AreEqual(BsonType.Int64, line["amountMinor"].BsonType);

        Assert.AreEqual(BsonType.String, SalesSamples.Rate().ToBsonDocument()["_id"].BsonType);
        Assert.AreEqual(BsonType.String, SalesSamples.Reporter().ToBsonDocument()["_id"].BsonType);
        Assert.AreEqual(BsonType.String, SalesSamples.Statement().ToBsonDocument()["_id"].BsonType);
    }

    /// <summary>少写一个 Utc 标注,读出来就是本地时间,而 DateTime 比较不看 Kind —— 账期会静默地错开。</summary>
    [TestMethod]
    public void EveryTimestamp_IsReadBackAsUtc()
    {
        AssertUtc(SalesSamples.Order());
        AssertUtc(SalesSamples.Order().Lines[0]);
        AssertUtc(SalesSamples.Rate());
        AssertUtc(SalesSamples.Reporter());
        AssertUtc(SalesSamples.Statement());

        static void AssertUtc<T>(T value)
        {
            T back = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<T>(value.ToBsonDocument());
            int seen = 0;
            foreach (System.Reflection.PropertyInfo property in typeof(T).GetProperties())
            {
                if (property.GetValue(back) is DateTime time)
                {
                    seen++;
                    Assert.AreEqual(DateTimeKind.Utc, time.Kind, $"{typeof(T).Name}.{property.Name}");
                    Assert.AreEqual(property.GetValue(value), time, $"{typeof(T).Name}.{property.Name}");
                }
            }
            Assert.IsGreaterThan(0, seen, $"{typeof(T).Name} 的样本里没有填时间,这条等于没测");
        }
    }

    [TestMethod]
    public void RateKey_UsesUnixSeconds()
    {
        DateTime at = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).UtcDateTime;
        Assert.AreEqual("a.b:1700000000", SalesRate.MakeId("a.b", at));
        Assert.AreEqual("a.b:1700000000", SalesRate.MakeId("a.b", at.AddMilliseconds(999)));
        Assert.AreEqual("a.b:1700000000", SalesRate.MakeId("a.b", at.ToLocalTime()), "主键不该跟着机器时区变");
        Assert.AreEqual("a.b:1700000000", SalesRate.MakeId("a.b", 1_700_000_000));
        Assert.ThrowsExactly<ArgumentException>(() => SalesRate.MakeId("a.b", DateTime.SpecifyKind(at, DateTimeKind.Unspecified)),
            "没写明时区的时间不许当成机器本地时间");
    }

    /// <summary>总开关默认关;仓库里带的 appsettings.json 也必须是关的。</summary>
    [TestMethod]
    public void Sales_IsDisabledByDefault()
    {
        Assert.IsFalse(new SalesOptions().Enabled);

        SalesOptions shipped = new ConfigurationBuilder()
                               .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
                               .Build().GetSection(SalesOptions.SectionName).Get<SalesOptions>()!;
        Assert.IsFalse(shipped.Enabled);
        Assert.AreEqual(0, shipped.PeriodUtcOffsetHours);
        Assert.AreEqual(60, shipped.CloseGraceMinutes);
        Assert.AreEqual(300, shipped.ClockSkewSeconds);
        Assert.AreEqual(120, shipped.ReportsPerMinute);
    }

    /// <summary>设置端点关着也挂,但必须要求登录。</summary>
    [TestMethod]
    public async Task SettingsEndpoint_RequiresLogin()
    {
        await using WebApplication app = WebApplication.CreateSlimBuilder().Build();
        app.MapSalesSettingsEndpoint();

        RouteEndpoint endpoint = (RouteEndpoint)Assert.ContainsSingle(((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints));
        Assert.AreEqual("/api/me/sales/settings", endpoint.RoutePattern.RawText);
        Assert.IsNotNull(endpoint.Metadata.GetMetadata<IAuthorizeData>());
        Assert.AreEqual("GET", Assert.ContainsSingle(endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods));
    }
}
