using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>归属人查询端点的 HTTP 那一层:谁能看、翻页参数、应答长什么样。</summary>
[TestClass]
public class SalesOwnerEndpointTests
{
    private const string PluginId = TestReporter.PluginId;
    private const string Root = $"/api/plugins/{PluginId}/sales";

    private static readonly string StatementId = SalesStatement.MakeId(PluginId, "2026-02", "CNY");

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    // ---- 谁能看。离线,查询换成假的 ----

    private static string[] Paths(string pluginId = PluginId) =>
    [
        $"/api/plugins/{pluginId}/sales/summary",
        $"/api/plugins/{pluginId}/sales/orders",
        $"/api/plugins/{pluginId}/sales/statements",
        $"/api/plugins/{pluginId}/sales/statements/{StatementId}"
    ];

    /// <summary>没登录 401;别人的插件 403;自己的可以看;审核员都可以看。</summary>
    [TestMethod]
    public async Task OnlyTheOwnerAndModeratorsGetIn()
    {
        FakeQueries queries = new();
        await using SalesApiHost host = await StartAsync(queries);
        foreach (string path in Paths())
        {
            await host.ExpectAsync(HttpStatusCode.Unauthorized, null, HttpMethod.Get, path, Ct);
            Assert.AreEqual(0, queries.Reads, $"{path}:没登录时不该碰库");
            await host.ExpectAsync(HttpStatusCode.Forbidden, SalesApiHost.Stranger, HttpMethod.Get, path, Ct);
            Assert.AreEqual(0, queries.Reads, $"{path}:不是自己的插件,除了归属人什么也不该查");
            await host.ExpectAsync(HttpStatusCode.OK, SalesApiHost.Owner, HttpMethod.Get, path, Ct);
            await host.ExpectAsync(HttpStatusCode.OK, SalesApiHost.Moderator, HttpMethod.Get, path, Ct);
            queries.Reads = 0;
        }
    }

    /// <summary>拥有一个插件,不等于能看别人的。</summary>
    [TestMethod]
    public async Task OwningOnePlugin_DoesNotOpenAnother()
    {
        FakeQueries queries = new();
        queries.Owners["example.other-plugin"] = SalesApiHost.Stranger;
        await using SalesApiHost host = await StartAsync(queries);
        foreach (string path in Paths("example.other-plugin"))
        {
            await host.ExpectAsync(HttpStatusCode.Forbidden, SalesApiHost.Owner, HttpMethod.Get, path, Ct);
        }
        foreach (string path in Paths("example.nope"))
        {
            await host.ExpectAsync(HttpStatusCode.NotFound, SalesApiHost.Owner, HttpMethod.Get, path, Ct);
            await host.ExpectAsync(HttpStatusCode.NotFound, SalesApiHost.Moderator, HttpMethod.Get, path, Ct);
        }
    }

    /// <summary>不靠上面那张手写的表:凡是挂在插件销售下面的查询,一律过归属判断。以后加的端点也逃不掉。</summary>
    [TestMethod]
    public async Task EverySalesQueryRoute_IsGuarded()
    {
        await using SalesApiHost host = await StartAsync(new());
        List<string> routes =
        [
            .. host.Routes.Where(r => r.Method == HttpMethod.Get && r.Route.StartsWith("/api/plugins/{pluginId}/sales/", StringComparison.Ordinal))
                   .Select(r => r.Route.Replace("{pluginId}", PluginId).Replace("{statementId}", StatementId))
        ];
        Assert.IsGreaterThanOrEqualTo(Paths().Length, routes.Count);
        foreach (string path in routes)
        {
            await host.ExpectAsync(HttpStatusCode.Unauthorized, null, HttpMethod.Get, path, Ct);
            await host.ExpectAsync(HttpStatusCode.Forbidden, SalesApiHost.Stranger, HttpMethod.Get, path, Ct);
        }
    }

    [TestMethod]
    public async Task Disabled_NothingIsMounted()
    {
        await using SalesApiHost host = await SalesApiHost.StartAsync(null, Ct, new() { Enabled = false });
        foreach (string path in Paths())
        {
            await host.ExpectAsync(HttpStatusCode.NotFound, SalesApiHost.Moderator, HttpMethod.Get, path, Ct);
        }
    }

    // ---- 翻页参数 ----

    [TestMethod]
    [DataRow("", 1, 20, 0)]
    [DataRow("?page=3&size=10", 3, 10, 20)]
    [DataRow("?page=0&size=0", 1, 1, 0)]
    [DataRow("?page=-5&size=100000", 1, 100, 0)]
    [DataRow("?page=2147483647&size=100", int.MaxValue, 100, int.MaxValue)]
    public async Task Paging_IsClamped(string query, int page, int size, int skip)
    {
        FakeQueries queries = new();
        await using SalesApiHost host = await StartAsync(queries);
        foreach (string path in (string[])["orders", "statements", $"statements/{StatementId}"])
        {
            JsonElement json = await host.ExpectAsync(HttpStatusCode.OK, SalesApiHost.Owner, HttpMethod.Get, $"{Root}/{path}{query}", Ct);
            json = json.TryGetProperty("lines", out JsonElement lines) ? lines : json;
            Assert.AreEqual((page, size), (json.GetProperty("page").GetInt32(), json.GetProperty("size").GetInt32()), path);
            Assert.AreEqual((skip, size), queries.LastPage, path);
        }
    }

    [TestMethod]
    [DataRow("", null)]
    [DataRow("?open=true", true)]
    [DataRow("?open=false", false)]
    public async Task Orders_PassesTheOpenFilter(string query, bool? open)
    {
        FakeQueries queries = new();
        await using SalesApiHost host = await StartAsync(queries);
        await host.ExpectAsync(HttpStatusCode.OK, SalesApiHost.Owner, HttpMethod.Get, $"{Root}/orders{query}", Ct);
        Assert.AreEqual(open, queries.LastOpen);
    }

    /// <summary>没设过比例时是 null,不是 0。</summary>
    [TestMethod]
    public async Task Summary_WithoutARate_SaysSo()
    {
        await using SalesApiHost host = await StartAsync(new());
        JsonElement summary = await host.ExpectAsync(HttpStatusCode.OK, SalesApiHost.Owner, HttpMethod.Get, $"{Root}/summary", Ct);
        Assert.AreEqual(JsonValueKind.Null, summary.GetProperty("rateBps").ValueKind);
    }

    [TestMethod]
    public async Task Statement_Unknown_Is404()
    {
        await using SalesApiHost host = await StartAsync(new());
        await host.ExpectAsync(HttpStatusCode.NotFound, SalesApiHost.Owner, HttpMethod.Get, $"{Root}/statements/{PluginId}:2026-01:CNY", Ct);
        // 编码过的冒号也认。
        await host.ExpectAsync(HttpStatusCode.OK, SalesApiHost.Owner, HttpMethod.Get, $"{Root}/statements/{Uri.EscapeDataString(StatementId)}", Ct);
    }

    // ---- 走一遍,并钉住应答的形状。需要 MARKET_TEST_MONGO ----

    /// <summary>概览里的每个数都要与订单列表里的账行、结算单列表里的合计对得上。</summary>
    [TestMethod]
    public async Task Summary_AgreesWithTheLists()
    {
        await using SalesMongoFixture mongo = await SalesTestLedger.OpenAsync(Ct);
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);

        JsonElement summary = await GetAsync(host, "summary");
        SalesJson.AssertFields(summary, "pluginId", "rateBps", "nextRate", "activeKeyIds", "open", "payable");
        Assert.AreEqual(PluginId, summary.GetProperty("pluginId").GetString());
        Assert.AreEqual(1_000, summary.GetProperty("rateBps").GetInt32());
        SalesJson.AssertFields(summary.GetProperty("nextRate"), "rateBps", "effectiveFrom");
        Assert.AreEqual("kid-active", string.Join(' ', summary.GetProperty("activeKeyIds").EnumerateArray().Select(k => k.GetString())));

        JsonElement[] orders = [.. (await GetAsync(host, "orders?size=100")).GetProperty("items").EnumerateArray()];
        JsonElement[] open = [.. summary.GetProperty("open").EnumerateArray()];
        Assert.AreEqual("CNY USD", string.Join(' ', open.Select(o => o.GetProperty("currency").GetString())));
        foreach (JsonElement totals in open)
        {
            SalesJson.AssertFields(totals, "currency", "saleCount", "refundCount", "grossMinor", "refundedMinor", "commissionMinor");
            StatementTotals expected = StatementTotals.Sum(
                orders.Where(o => o.GetProperty("currency").GetString() == totals.GetProperty("currency").GetString()
                                  && o.GetProperty("voidedAt").ValueKind == JsonValueKind.Null)
                      .SelectMany(o => o.GetProperty("lines").EnumerateArray())
                      .Where(l => l.GetProperty("statementId").ValueKind == JsonValueKind.Null)
                      .Select(l => new StatementLine(l.GetProperty("kind").GetString()!, l.GetProperty("amountMinor").GetInt64(), l.GetProperty("commissionMinor").GetInt64())));
            Assert.IsGreaterThan(0, expected.SaleCount + expected.RefundCount, "一行都没有的话,下面那句等于没比");
            Assert.AreEqual(expected, new StatementTotals(
                totals.GetProperty("saleCount").GetInt32(), totals.GetProperty("refundCount").GetInt32(),
                totals.GetProperty("grossMinor").GetInt64(), totals.GetProperty("refundedMinor").GetInt64(), totals.GetProperty("commissionMinor").GetInt64()));
        }

        JsonElement[] statements = [.. (await GetAsync(host, "statements")).GetProperty("items").EnumerateArray()];
        JsonElement payable = summary.GetProperty("payable").EnumerateArray().Single();
        SalesJson.AssertFields(payable, "currency", "statementCount", "commissionMinor");
        JsonElement[] issued = [.. statements.Where(s => s.GetProperty("status").GetString() == "issued")];
        Assert.HasCount(2, issued);
        Assert.AreEqual(issued.Length, payable.GetProperty("statementCount").GetInt32());
        Assert.AreEqual(issued.Sum(s => s.GetProperty("commissionMinor").GetInt64()), payable.GetProperty("commissionMinor").GetInt64());
    }

    [TestMethod]
    public async Task Orders_Shape()
    {
        await using SalesMongoFixture mongo = await SalesTestLedger.OpenAsync(Ct);
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);

        JsonElement page = await GetAsync(host, "orders");
        SalesJson.AssertFields(page, "total", "page", "size", "items");
        Assert.AreEqual(page.GetProperty("total").GetInt32(), page.GetProperty("items").GetArrayLength());
        JsonElement order = page.GetProperty("items").EnumerateArray().Single(o => o.GetProperty("orderRef").GetString() == "part-stamped");
        SalesJson.AssertFields(order, "orderRef", "currency", "grossMinor", "rateBps", "commissionMinor", "refundedMinor",
            "refundedCommissionMinor", "sku", "createdAt", "voidedAt", "voidReason", "lines");
        JsonElement[] lines = [.. order.GetProperty("lines").EnumerateArray()];
        SalesJson.AssertFields(lines[0], "key", "kind", "amountMinor", "commissionMinor", "occurredAt", "postedAt", "keyId", "eventId", "statementId");
        Assert.AreEqual(StatementId, lines[0].GetProperty("statementId").GetString());
        Assert.AreEqual(JsonValueKind.Null, lines[1].GetProperty("statementId").ValueKind);
        Assert.AreEqual(-300, lines[1].GetProperty("amountMinor").GetInt64(), "退款行是负数");
        SalesJson.Utc(order.GetProperty("createdAt"));
        SalesJson.Utc(lines[1].GetProperty("postedAt"));

        JsonElement voided = page.GetProperty("items").EnumerateArray().Single(o => o.GetProperty("orderRef").GetString() == "voided");
        SalesJson.Utc(voided.GetProperty("voidedAt"));
        Assert.AreEqual("冒名上报", voided.GetProperty("voidReason").GetString());
    }

    [TestMethod]
    public async Task Statement_Shape()
    {
        await using SalesMongoFixture mongo = await SalesTestLedger.OpenAsync(Ct);
        await using SalesApiHost host = await SalesApiHost.StartAsync(mongo.Db, Ct);
        string[] fields =
        [
            "id", "period", "currency", "periodEnd", "status", "saleCount", "refundCount", "grossMinor", "refundedMinor",
            "commissionMinor", "createdAt", "issuedAt", "settledAt", "paymentRef"
        ];

        JsonElement list = await GetAsync(host, "statements");
        SalesJson.AssertFields(list, "total", "page", "size", "items");
        foreach (JsonElement statement in list.GetProperty("items").EnumerateArray())
        {
            SalesJson.AssertFields(statement, fields);
            SalesJson.Utc(statement.GetProperty("periodEnd"));
        }

        JsonElement detail = await GetAsync(host, $"statements/{StatementId}");
        SalesJson.AssertFields(detail, "statement", "lines");
        SalesJson.AssertFields(detail.GetProperty("statement"), fields);
        Assert.AreEqual("settled", detail.GetProperty("statement").GetProperty("status").GetString());
        Assert.AreEqual("PAY-1", detail.GetProperty("statement").GetProperty("paymentRef").GetString());
        JsonElement lines = detail.GetProperty("lines");
        SalesJson.AssertFields(lines, "total", "page", "size", "items");
        JsonElement line = lines.GetProperty("items").EnumerateArray().First();
        SalesJson.AssertFields(line, "orderRef", "sku", "rateBps", "key", "kind", "amountMinor", "commissionMinor", "occurredAt", "postedAt");
        SalesJson.Utc(line.GetProperty("postedAt"));

        // 别的插件的结算单,换到自己的路径下也看不到。
        await host.ExpectAsync(HttpStatusCode.NotFound, SalesApiHost.Owner, HttpMethod.Get,
            $"{Root}/statements/{SalesStatement.MakeId(SalesTestLedger.OtherPluginId, "2026-02", "CNY")}", Ct);
    }

    // ---- 工具 ----

    private Task<JsonElement> GetAsync(SalesApiHost host, string path) =>
        host.ExpectAsync(HttpStatusCode.OK, SalesApiHost.Owner, HttpMethod.Get, $"{Root}/{path}", Ct);

    private Task<SalesApiHost> StartAsync(FakeQueries queries) =>
        SalesApiHost.StartAsync(null, Ct, configure: services =>
        {
            services.RemoveAll<ISalesQueryStore>();
            services.AddSingleton<ISalesQueryStore>(queries);
            services.RemoveAll<ISalesLedgerStore>();
            services.AddSingleton<ISalesLedgerStore>(new FakeSalesLedger());
        });

    /// <summary>只有一个插件、一张结算单,其余全空。</summary>
    private sealed class FakeQueries : ISalesQueryStore
    {
        public Dictionary<string, string> Owners { get; } = new() { [PluginId] = SalesApiHost.Owner };

        /// <summary>除「归属人是谁」之外查了几次。</summary>
        public int Reads { get; set; }

        public (int Skip, int Take) LastPage { get; private set; }

        public bool? LastOpen { get; private set; }

        public Task<string?> FindOwnerAsync(string pluginId, CancellationToken cancellationToken) =>
            Task.FromResult(Owners.GetValueOrDefault(pluginId));

        public Task<IReadOnlyList<SalesReporter>> GetReportersAsync(string pluginId, CancellationToken cancellationToken) => Empty<SalesReporter>();

        public Task<IReadOnlyList<SalesOpenTotals>> GetOpenTotalsAsync(IReadOnlyCollection<string> pluginIds, CancellationToken cancellationToken) =>
            Empty<SalesOpenTotals>();

        public Task<IReadOnlyList<SalesPayableTotals>> GetPayableTotalsAsync(string pluginId, CancellationToken cancellationToken) =>
            Empty<SalesPayableTotals>();

        public Task<SalesPage<SalesOrder>> ListOrdersAsync(string pluginId, bool? open, int skip, int take, CancellationToken cancellationToken)
        {
            LastOpen = open;
            return Page<SalesOrder>(skip, take);
        }

        public Task<SalesPage<SalesStatement>> ListStatementsAsync(string pluginId, int skip, int take, CancellationToken cancellationToken) =>
            Page<SalesStatement>(skip, take);

        public Task<SalesStatement?> FindStatementAsync(string pluginId, string statementId, CancellationToken cancellationToken)
        {
            Reads++;
            SalesStatement statement = SalesSamples.Statement();
            statement.Id = statementId;
            return Task.FromResult(statementId == StatementId ? statement : null);
        }

        public Task<SalesPage<SalesBookedLine>> ListStatementLinesAsync(
            string pluginId, string statementId, int skip, int take, CancellationToken cancellationToken) => Page<SalesBookedLine>(skip, take);

        private Task<IReadOnlyList<T>> Empty<T>()
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<T>>([]);
        }

        private Task<SalesPage<T>> Page<T>(int skip, int take)
        {
            Reads++;
            LastPage = (skip, take);
            return Task.FromResult(new SalesPage<T>(0, []));
        }
    }
}
