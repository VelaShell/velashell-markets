using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MongoDB.Driver;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary>销售分成管理端点的 HTTP 那一层:谁能进、入参怎么挡、应答长什么样。</summary>
[TestClass]
public class SalesModerationEndpointTests
{
    private const string Plugins = "/api/moderation/sales/plugins";
    private const string Plugin = $"{Plugins}/{TestReporter.PluginId}";

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    // ---- 谁能进 ----

    private static readonly (HttpMethod Method, string Path)[] Endpoints =
    [
        (HttpMethod.Get, Plugins),
        (HttpMethod.Get, $"{Plugin}/reporters"),
        (HttpMethod.Post, $"{Plugin}/reporters"),
        (HttpMethod.Post, $"{Plugin}/reporters/0123456789abcdef/revoke"),
        (HttpMethod.Get, $"{Plugin}/rates"),
        (HttpMethod.Post, $"{Plugin}/rates"),
        (HttpMethod.Post, $"{Plugin}/orders/void")
    ];

    /// <summary>没登录 401,登录了但不是审核员 403 —— 插件归属人也不例外。</summary>
    [TestMethod]
    public async Task OnlyModeratorsGetIn()
    {
        await using SalesApiHost host = await SalesApiHost.StartAsync(null, Ct);
        foreach ((HttpMethod method, string path) in Endpoints)
        {
            await host.ExpectAsync(HttpStatusCode.Unauthorized, null, method, path, Ct);
            await host.ExpectAsync(HttpStatusCode.Forbidden, SalesApiHost.Stranger, method, path, Ct);
            await host.ExpectAsync(HttpStatusCode.Forbidden, SalesApiHost.Owner, method, path, Ct);
        }
    }

    /// <summary>不靠上面那张手写的表:凡是挂在审核台下面的,一律要审核员。以后加的端点也逃不掉。</summary>
    [TestMethod]
    public async Task EveryModerationRoute_IsGuarded()
    {
        await using SalesApiHost host = await SalesApiHost.StartAsync(null, Ct);
        List<(HttpMethod Method, string Route)> routes = [.. host.Routes.Where(r => r.Route.StartsWith("/api/moderation/", StringComparison.Ordinal))];
        Assert.IsGreaterThanOrEqualTo(Endpoints.Length, routes.Count);
        foreach ((HttpMethod method, string route) in routes)
        {
            string path = System.Text.RegularExpressions.Regex.Replace(route, @"\{[^}]+\}", "x");
            await host.ExpectAsync(HttpStatusCode.Unauthorized, null, method, path, Ct);
            await host.ExpectAsync(HttpStatusCode.Forbidden, SalesApiHost.Owner, method, path, Ct);
        }
    }

    [TestMethod]
    public async Task Disabled_NothingIsMounted()
    {
        await using SalesApiHost host = await SalesApiHost.StartAsync(null, Ct, new() { Enabled = false });
        foreach ((HttpMethod method, string path) in Endpoints)
        {
            await host.ExpectAsync(HttpStatusCode.NotFound, SalesApiHost.Moderator, method, path, Ct);
        }
    }

    // ---- 入参。都在碰库之前就挡下 ----

    [TestMethod]
    public async Task AddReporter_BadInput_Is400()
    {
        await using SalesApiHost host = await SalesApiHost.StartAsync(null, Ct);
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa wrongCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        string pem = key.ExportSubjectPublicKeyInfoPem();
        object[] bodies =
        [
            new { },
            new { publicKeyPem = pem },
            new { label = "  ", publicKeyPem = pem },
            new { label = new string('x', SalesAdminService.MaxLabelLength + 1), publicKeyPem = pem },
            new { label = "收款服务器" },
            new { label = "收款服务器", publicKeyPem = "不是公钥" },
            new { label = "收款服务器", publicKeyPem = wrongCurve.ExportSubjectPublicKeyInfoPem() },
            new { label = "收款服务器", publicKeyPem = key.ExportPkcs8PrivateKeyPem() }
        ];
        foreach (object body in bodies)
        {
            await ExpectErrorAsync(host, HttpStatusCode.BadRequest, $"{Plugin}/reporters", body);
        }
    }

    [TestMethod]
    public async Task AddRate_BadInput_Is400()
    {
        await using SalesApiHost host = await SalesApiHost.StartAsync(null, Ct);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        object[] bodies =
        [
            new { },
            new { rateBps = -1 },
            new { rateBps = 10_001 },
            new { rateBps = 1_000, note = new string('x', SalesAdminService.MaxTextLength + 1) },
            // 不许追溯。
            new { rateBps = 1_000, effectiveFrom = now - 1 },
            new { rateBps = 1_000, effectiveFrom = now - 86_400 },
            new { rateBps = 1_000, effectiveFrom = 0 },
            new { rateBps = 1_000, effectiveFrom = -1 },
            // 最多约到一年后。
            new { rateBps = 1_000, effectiveFrom = DateTimeOffset.UtcNow.AddYears(1).AddMinutes(1).ToUnixTimeSeconds() },
            // 误填成毫秒。
            new { rateBps = 1_000, effectiveFrom = (now + 86_400) * 1_000 },
            new { rateBps = 1_000, effectiveFrom = long.MaxValue }
        ];
        foreach (object body in bodies)
        {
            await ExpectErrorAsync(host, HttpStatusCode.BadRequest, $"{Plugin}/rates", body);
        }
    }

    /// <summary>生效时间只收 unix 秒:时间文字不带时区时会被当成服务器的本地时间,干脆整个不收。</summary>
    [TestMethod]
    [DataRow("2099-01-01T00:00:00")]
    [DataRow("2099-01-01T00:00:00Z")]
    public async Task AddRate_TimeAsText_Is400(string effectiveFrom)
    {
        await using SalesApiHost host = await SalesApiHost.StartAsync(null, Ct);
        using HttpResponseMessage response = await host.SendAsync(
            SalesApiHost.Moderator, HttpMethod.Post, $"{Plugin}/rates", Ct, new { rateBps = 1_000, effectiveFrom });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public void EffectiveFrom_MustBeLaterThanNow()
    {
        DateTimeOffset now = new(2026, 3, 1, 8, 0, 0, 500, TimeSpan.Zero);
        long second = now.ToUnixTimeSeconds();

        Assert.IsTrue(SalesAdminService.TryResolveEffectiveFrom(null, now, out DateTimeOffset from, out _));
        Assert.AreEqual(now, from);
        Assert.IsTrue(SalesAdminService.TryResolveEffectiveFrom(second + 1, now, out from, out _));
        Assert.AreEqual(new(2026, 3, 1, 8, 0, 1, TimeSpan.Zero), from);
        Assert.AreEqual(TimeSpan.Zero, from.Offset);
        Assert.IsFalse(SalesAdminService.TryResolveEffectiveFrom(second, now, out _, out string? error), "同一秒里已经过去的那半秒也是追溯");
        Assert.IsNotNull(error);
        DateTimeOffset whole = now.AddMilliseconds(-500);
        Assert.IsFalse(SalesAdminService.TryResolveEffectiveFrom(second, whole, out _, out _), "恰好等于现在也不行");
        long yearLater = new DateTimeOffset(2027, 3, 1, 8, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Assert.IsTrue(SalesAdminService.TryResolveEffectiveFrom(yearLater, now, out _, out _), "恰好一年可以");
        Assert.IsFalse(SalesAdminService.TryResolveEffectiveFrom(yearLater + 1, now, out _, out error));
        StringAssert.Contains(error, "一年");
        Assert.IsFalse(SalesAdminService.TryResolveEffectiveFrom(253_402_300_799, now, out _, out _));
        Assert.IsFalse(SalesAdminService.TryResolveEffectiveFrom(253_402_300_800, now, out _, out _), "大到换算不成时刻的也不许抛");
    }

    [TestMethod]
    public async Task RevokeAndVoid_NeedAReason()
    {
        await using SalesApiHost host = await SalesApiHost.StartAsync(null, Ct);
        string tooLong = new('x', SalesAdminService.MaxTextLength + 1);
        foreach (string? reason in (string?[])[null, "", "  ", tooLong])
        {
            await ExpectErrorAsync(host, HttpStatusCode.BadRequest, $"{Plugin}/reporters/0123456789abcdef/revoke", new { reason });
            await ExpectErrorAsync(host, HttpStatusCode.BadRequest, $"{Plugin}/orders/void", new { orderRef = "order-1", reason });
        }
        await ExpectErrorAsync(host, HttpStatusCode.BadRequest, $"{Plugin}/orders/void", new { reason = "测试" });
        await ExpectErrorAsync(host, HttpStatusCode.BadRequest, $"{Plugin}/orders/void", new { orderRef = "", reason = "测试" });
    }

    // ---- 走一遍,并钉住应答的形状。需要 MARKET_TEST_MONGO ----

    [TestMethod]
    public async Task Reporters_AddListRevoke()
    {
        await using SalesMongoFixture mongo = await OpenAsync();
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string keyId = ReporterKey.ComputeKeyId(key.ExportSubjectPublicKeyInfo());
        object body = new { label = "收款服务器", publicKeyPem = key.ExportSubjectPublicKeyInfoPem() };

        JsonElement empty = await GetAsync(host, $"{Plugin}/reporters");
        SalesJson.AssertFields(empty, "maxActive", "items");
        Assert.AreEqual(4, empty.GetProperty("maxActive").GetInt32());
        Assert.AreEqual(0, empty.GetProperty("items").GetArrayLength());

        await ExpectErrorAsync(host, HttpStatusCode.Conflict, $"{Plugin}/reporters", body);
        await PostAsync(host, $"{Plugin}/rates", new { rateBps = 0 });
        JsonElement added = await PostAsync(host, $"{Plugin}/reporters", body);
        SalesJson.AssertFields(added, "keyId", "label", "status", "addedAt", "addedBySubject", "revokedAt", "revokedBySubject", "revokeReason");
        Assert.AreEqual(keyId, added.GetProperty("keyId").GetString());
        Assert.AreEqual("active", added.GetProperty("status").GetString());
        Assert.AreEqual(SalesApiHost.Moderator, added.GetProperty("addedBySubject").GetString());
        SalesJson.Utc(added.GetProperty("addedAt"));
        Assert.AreEqual(JsonValueKind.Null, added.GetProperty("revokedAt").ValueKind);

        await ExpectErrorAsync(host, HttpStatusCode.Conflict, $"{Plugin}/reporters", body);
        await ExpectErrorAsync(host, HttpStatusCode.NotFound, $"{Plugins}/example.nope/reporters", body);
        await ExpectErrorAsync(host, HttpStatusCode.NotFound, $"{Plugin}/reporters/0000000000000000/revoke", new { reason = "测试" });

        await PostAsync(host, $"{Plugin}/reporters/{keyId}/revoke", new { reason = "换钥" }, HttpStatusCode.NoContent);
        await ExpectErrorAsync(host, HttpStatusCode.Conflict, $"{Plugin}/reporters/{keyId}/revoke", new { reason = "换钥" });
        JsonElement only = (await GetAsync(host, $"{Plugin}/reporters")).GetProperty("items").EnumerateArray().Single();
        Assert.AreEqual("revoked", only.GetProperty("status").GetString());
        Assert.AreEqual("换钥", only.GetProperty("revokeReason").GetString());
        Assert.AreEqual(SalesApiHost.Moderator, only.GetProperty("revokedBySubject").GetString());
    }

    [TestMethod]
    public async Task Rates_AddAndList()
    {
        await using SalesMongoFixture mongo = await OpenAsync();
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);
        long soon = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();

        JsonElement empty = await GetAsync(host, $"{Plugin}/rates");
        SalesJson.AssertFields(empty, "currentRateBps", "items");
        Assert.AreEqual(JsonValueKind.Null, empty.GetProperty("currentRateBps").ValueKind, "没设过与设成 0 要分得开");

        await mongo.Db.SalesRates.InsertOneAsync(new()
        {
            Id = SalesRate.MakeId(TestReporter.PluginId, 1_760_000_000),
            PluginId = TestReporter.PluginId,
            RateBps = 900,
            EffectiveFrom = DateTimeOffset.FromUnixTimeSeconds(1_760_000_000).UtcDateTime,
            SetAt = DateTimeOffset.FromUnixTimeSeconds(1_760_000_000).UtcDateTime,
            SetBySubject = "sub-mod"
        }, cancellationToken: Ct);
        JsonElement added = await PostAsync(host, $"{Plugin}/rates", new { rateBps = 1_000 });
        SalesJson.AssertFields(added, "rateBps", "effectiveFrom", "setAt", "setBySubject", "note");
        Assert.AreEqual(added.GetProperty("setAt").GetString(), added.GetProperty("effectiveFrom").GetString(), "不填就是立即");
        JsonElement later = await PostAsync(host, $"{Plugin}/rates", new { rateBps = 0, effectiveFrom = soon, note = "停止分成" });
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(soon).UtcDateTime, SalesJson.Utc(later.GetProperty("effectiveFrom")));
        await ExpectErrorAsync(host, HttpStatusCode.Conflict, $"{Plugin}/rates", new { rateBps = 5, effectiveFrom = soon });

        JsonElement rates = await GetAsync(host, $"{Plugin}/rates");
        Assert.AreEqual(1_000, rates.GetProperty("currentRateBps").GetInt32());
        JsonElement[] items = [.. rates.GetProperty("items").EnumerateArray()];
        SalesJson.AssertFields(items[0], "rateBps", "effectiveFrom", "state", "setAt", "setBySubject", "note");
        Assert.AreEqual("0 upcoming,1000 current,900 past",
            string.Join(',', items.Select(i => $"{i.GetProperty("rateBps").GetInt32()} {i.GetProperty("state").GetString()}")));
        Assert.AreEqual("停止分成", items[0].GetProperty("note").GetString());
        Assert.IsTrue(items.All(i => SalesJson.Utc(i.GetProperty("effectiveFrom")) > DateTime.UnixEpoch));
    }

    /// <summary>两头的边界都设得了:0 = 不分成,10000 = 全归平台。</summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(10_000)]
    public async Task Rates_BothEndsAreAllowed(int rateBps)
    {
        await using SalesMongoFixture mongo = await OpenAsync();
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);

        Assert.AreEqual(rateBps, (await PostAsync(host, $"{Plugin}/rates", new { rateBps })).GetProperty("rateBps").GetInt32());
        Assert.AreEqual(rateBps, (await GetAsync(host, $"{Plugin}/rates")).GetProperty("currentRateBps").GetInt32());
        Assert.AreEqual(rateBps, (await GetAsync(host, Plugins)).EnumerateArray().Single().GetProperty("rateBps").GetInt32());
    }

    /// <summary>没有这个插件(含大小写写错)是 404,不是一张空表 —— 空表的意思是「还没登记过」。</summary>
    [TestMethod]
    [DataRow("reporters")]
    [DataRow("rates")]
    public async Task Lists_UnknownPlugin_Is404(string list)
    {
        await using SalesMongoFixture mongo = await OpenAsync();
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);
        await GetAsync(host, $"{Plugin}/{list}");

        foreach (string pluginId in (string[])["example.nope", TestReporter.PluginId.ToUpperInvariant()])
        {
            JsonElement json = await host.ExpectAsync(
                HttpStatusCode.NotFound, SalesApiHost.Moderator, HttpMethod.Get, $"{Plugins}/{pluginId}/{list}", Ct);
            SalesJson.AssertFields(json, "error");
        }
    }

    /// <summary>订单号放在请求体里,所以连 <c>..</c> 这种放不进路径的也作废得了。</summary>
    [TestMethod]
    [DataRow("order-1")]
    [DataRow(".")]
    [DataRow("..")]
    public async Task Void_ReachesAnyOrderRef(string orderRef)
    {
        await using SalesMongoFixture mongo = await OpenAsync();
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);
        SalesOrder order = SalesTestOrders.Paid(orderRef);
        await mongo.Db.SalesOrders.InsertOneAsync(order, cancellationToken: Ct);

        await PostAsync(host, $"{Plugin}/orders/void", new { orderRef, reason = "测试" }, HttpStatusCode.NoContent);
        await ExpectErrorAsync(host, HttpStatusCode.Conflict, $"{Plugin}/orders/void", new { orderRef, reason = "测试" });
        await ExpectErrorAsync(host, HttpStatusCode.NotFound, $"{Plugin}/orders/void", new { orderRef = "order-9", reason = "测试" });

        SalesOrder stored = await mongo.Db.SalesOrders.Find(_ => true).SingleAsync(Ct);
        Assert.AreEqual(SalesApiHost.Moderator, stored.VoidedBySubject);
    }

    [TestMethod]
    public async Task Overview_Shape()
    {
        await using SalesMongoFixture mongo = await OpenAsync();
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);
        Assert.AreEqual(0, (await GetAsync(host, Plugins)).GetArrayLength());

        // 只约了将来的:现在等于没设。
        await PostAsync(host, $"{Plugin}/rates", new { rateBps = 3_000, effectiveFrom = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds() });
        Assert.AreEqual(JsonValueKind.Null, (await GetAsync(host, Plugins)).EnumerateArray().Single().GetProperty("rateBps").ValueKind);
        await mongo.Db.SalesRates.DeleteManyAsync(_ => true, Ct);

        await PostAsync(host, $"{Plugin}/rates", new { rateBps = 1_000 });
        await mongo.Db.SalesOrders.InsertOneAsync(SalesTestOrders.Paid("order-1"), cancellationToken: Ct);

        JsonElement only = (await GetAsync(host, Plugins)).EnumerateArray().Single();
        SalesJson.AssertFields(only,
            "pluginId", "displayName", "ownerSubject", "ownerName", "rateBps", "nextRate", "activeReporters", "totalReporters", "open");
        Assert.AreEqual(TestReporter.PluginId, only.GetProperty("pluginId").GetString());
        Assert.AreEqual("Sample", only.GetProperty("displayName").GetString());
        Assert.AreEqual(1_000, only.GetProperty("rateBps").GetInt32());
        Assert.AreEqual(JsonValueKind.Null, only.GetProperty("nextRate").ValueKind);
        JsonElement open = only.GetProperty("open").EnumerateArray().Single();
        SalesJson.AssertFields(open, "currency", "saleCount", "refundCount", "grossMinor", "refundedMinor", "commissionMinor");
        Assert.AreEqual(1_000, open.GetProperty("grossMinor").GetInt64());

        await PostAsync(host, $"{Plugin}/rates", new { rateBps = 2_000, effectiveFrom = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() });
        JsonElement next = (await GetAsync(host, Plugins)).EnumerateArray().Single().GetProperty("nextRate");
        SalesJson.AssertFields(next, "rateBps", "effectiveFrom");
        Assert.AreEqual(2_000, next.GetProperty("rateBps").GetInt32());
    }

    // ---- 工具 ----

    private async Task<SalesMongoFixture> OpenAsync()
    {
        SalesMongoFixture mongo = SalesMongoFixture.Open();
        await mongo.Db.Plugins.InsertOneAsync(
            new() { Id = TestReporter.PluginId, OwnerSubject = SalesApiHost.Owner, OwnerName = "Owner", DisplayName = "Sample" }, cancellationToken: Ct);
        return mongo;
    }

    private Task<JsonElement> GetAsync(SalesApiHost host, string path) =>
        host.ExpectAsync(HttpStatusCode.OK, SalesApiHost.Moderator, HttpMethod.Get, path, Ct);

    private Task<JsonElement> PostAsync(SalesApiHost host, string path, object body, HttpStatusCode status = HttpStatusCode.OK) =>
        host.ExpectAsync(status, SalesApiHost.Moderator, HttpMethod.Post, path, Ct, body);

    private async Task ExpectErrorAsync(SalesApiHost host, HttpStatusCode status, string path, object body)
    {
        JsonElement json = await PostAsync(host, path, body, status);
        SalesJson.AssertFields(json, "error");
        Assert.IsFalse(string.IsNullOrWhiteSpace(json.GetProperty("error").GetString()));
    }
}
