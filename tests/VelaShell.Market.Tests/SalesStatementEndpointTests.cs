using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>结算单端点的 HTTP 那一层:谁能用、参数校验、应答的形状。账本身由 <see cref="SalesStatementMongoTests" /> 守。</summary>
[TestClass]
public class SalesStatementEndpointTests
{
    private const string Root = "/api/moderation/sales/statements";
    private const string StatementId = $"{TestReporter.PluginId}:2026-01:CNY";

    private static readonly string[] StatementFields =
    [
        "id", "pluginId", "period", "currency", "periodEnd", "status", "ownerSubject", "ownerName", "saleCount", "refundCount",
        "grossMinor", "refundedMinor", "commissionMinor", "createdAt", "createdBySubject", "issuedAt", "issuedBySubject", "settledAt", "settledBySubject",
        "paymentRef", "settleNote"
    ];

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    // ---- 谁能用 ----

    [TestMethod]
    [DataRow("POST", Root)]
    [DataRow("GET", Root)]
    [DataRow("POST", $"{Root}/{StatementId}/settle")]
    public async Task OnlyModerators(string method, string path)
    {
        // 没有库:权限若没挡住,请求会因为取不到库而 500。
        await using Host host = await Host.StartAsync(new() { Enabled = true }, null, Ct);

        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(null));
        Assert.AreEqual(HttpStatusCode.Forbidden, await StatusAsync("sub-owner"));

        async Task<HttpStatusCode> StatusAsync(string? subject)
        {
            using HttpResponseMessage response = await host.SendAsync(method, path, subject, method == "POST" ? "{}" : null, Ct);
            return response.StatusCode;
        }
    }

    [TestMethod]
    public async Task Disabled_NothingIsMounted()
    {
        await using Host host = await Host.StartAsync(new() { Enabled = false }, null, Ct);

        foreach ((string method, string path) in ((string, string)[])[("POST", Root), ("GET", Root), ("POST", $"{Root}/{StatementId}/settle")])
        {
            using HttpResponseMessage response = await host.SendAsync(method, path, Host.Moderator, method == "POST" ? "{}" : null, Ct);
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, $"{method} {path}");
        }
    }

    // ---- 启动期校验 ----

    [TestMethod]
    [DataRow(-13, 60)]
    [DataRow(15, 60)]
    [DataRow(0, -1)]
    [DataRow(0, 0)]
    [DataRow(0, 4)]
    public void Enabled_NonsenseScheduleFailsAtStartup(int offsetHours, int graceMinutes) =>
        Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddSales(
            new() { Enabled = true, PeriodUtcOffsetHours = offsetHours, CloseGraceMinutes = graceMinutes }));

    [TestMethod]
    [DataRow(-12, 5)]
    [DataRow(14, 60)]
    public void Enabled_ExtremeButValidScheduleStarts(int offsetHours, int graceMinutes)
    {
        ServiceCollection services = new();
        services.AddSales(new() { Enabled = true, PeriodUtcOffsetHours = offsetHours, CloseGraceMinutes = graceMinutes });
        Assert.IsTrue(services.Any(s => s.ServiceType == typeof(ISalesStatementStore) && s.ImplementationType == typeof(SalesStatementStore)));
        Assert.IsTrue(services.Any(s => s.ServiceType == typeof(StatementService) && s.Lifetime == ServiceLifetime.Singleton),
            "必须是单例:同一实例里一次只出一轮单,靠的是它里面的那把锁");
    }

    /// <summary>关着时写错也不妨碍启动。</summary>
    [TestMethod]
    public void Disabled_NonsenseScheduleIsIgnored()
    {
        ServiceCollection services = new();
        services.AddSales(new() { Enabled = false, PeriodUtcOffsetHours = 99, CloseGraceMinutes = -1 });
        Assert.IsEmpty(services);
    }

    // ---- 走一遍 ----

    /// <summary>出单 → 查 → 标已结,连同各种拒绝。一个流程走完,应答的字段名逐个核对。</summary>
    [TestMethod]
    public async Task IssueListSettle()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        await using Host host = await Host.StartAsync(new() { Enabled = true }, mongo.Db, Ct);
        await mongo.Db.Plugins.InsertOneAsync(
            new() { Id = TestReporter.PluginId, OwnerSubject = "sub-owner", OwnerName = "Owner", DisplayName = "Sample" }, cancellationToken: Ct);
        SalesOrder order = SalesSamples.Order();
        order.Id = SalesOrder.MakeId(TestReporter.PluginId, order.OrderRef);
        order.PluginId = TestReporter.PluginId;
        order.Currency = "CNY";
        order.VoidedAt = null;
        order.Lines.RemoveAt(1);
        order.Lines[0].StatementId = null;
        await mongo.Db.SalesOrders.InsertOneAsync(order, cancellationToken: Ct);

        // 账期写错、没过完。
        foreach (string body in (string[])["""{}""", """{"period":null}""", """{"period":"2026-1"}""", """{"period":"2026-13"}""", """{"period":"2026-01-01"}"""])
        {
            await FailsAsync(host.PostAsync(Root, body, Ct), 400, "bad_request", body);
        }
        host.Now = new(2026, 2, 1, 0, 59, 59, TimeSpan.Zero);
        JsonElement early = await JsonAsync(host.PostAsync(Root, """{"period":"2026-01"}""", Ct), 409, ["error", "code", "notBefore"]);
        Assert.AreEqual("period_not_closed", early.GetProperty("code").GetString());
        Assert.AreEqual("2026-02-01T01:00:00Z", early.GetProperty("notBefore").GetString());
        await FailsAsync(SettleAsync("""{"paymentRef":"PAY-1"}"""), 404, "statement_not_found");

        // 没出完的不许结。
        host.Now = new(2026, 2, 1, 1, 0, 0, TimeSpan.Zero);
        SalesStatement building = SalesSamples.Statement();
        building.Status = SalesStatementStatus.Building;
        (building.IssuedAt, building.SettledAt, building.SettledBySubject, building.PaymentRef, building.SettleNote) = (null, null, null, null, null);
        await mongo.Db.SalesStatements.InsertOneAsync(building, cancellationToken: Ct);
        await FailsAsync(host.PostAsync($"{Root}/{building.Id}/settle", """{"paymentRef":"PAY-1"}""", Ct), 409, "statement_not_issued");
        await mongo.Db.SalesStatements.DeleteOneAsync(s => s.Id == building.Id, Ct);

        // 出单;再点一次,只有 completed 不同。
        JsonElement issued = await JsonAsync(host.PostAsync(Root, """{"period":"2026-01"}""", Ct), 200, ["period", "completed", "failures", "statements"]);
        Assert.AreEqual("2026-01", issued.GetProperty("period").GetString());
        Assert.AreEqual($"""["{StatementId}"]""", issued.GetProperty("completed").GetRawText());
        Assert.AreEqual(0, issued.GetProperty("failures").GetArrayLength());
        JsonElement statement = issued.GetProperty("statements").EnumerateArray().Single();
        AssertFields(StatementFields, statement);
        Assert.AreEqual(StatementId, statement.GetProperty("id").GetString());
        Assert.AreEqual("issued", statement.GetProperty("status").GetString());
        Assert.AreEqual(617_000_000, statement.GetProperty("commissionMinor").GetInt64());
        Assert.AreEqual("2026-02-01T00:00:00Z", statement.GetProperty("periodEnd").GetString());
        Assert.AreEqual(Host.Moderator, statement.GetProperty("createdBySubject").GetString());
        Assert.AreEqual(Host.Moderator, statement.GetProperty("issuedBySubject").GetString());
        Assert.AreEqual(JsonValueKind.Null, statement.GetProperty("settledAt").ValueKind);
        JsonElement again = await JsonAsync(host.PostAsync(Root, """{"period":"2026-01"}""", Ct), 200, ["period", "completed", "failures", "statements"]);
        Assert.AreEqual("[]", again.GetProperty("completed").GetRawText());
        Assert.AreEqual(issued.GetProperty("statements").GetRawText(), again.GetProperty("statements").GetRawText());

        // 列表。
        foreach ((string query, int total) in ((string, int)[])
                 [("", 1), ("?period=2026-01", 1), ("?period=2026-02", 0), ("?status=issued", 1), ("?status=settled", 0), ("?period=&status=", 1)])
        {
            JsonElement list = await JsonAsync(host.SendAsync("GET", Root + query, Host.Moderator, null, Ct), 200, ["total", "page", "size", "items"]);
            Assert.AreEqual(total, list.GetProperty("total").GetInt32(), query);
            Assert.AreEqual(total, list.GetProperty("items").GetArrayLength(), query);
            Assert.AreEqual(1, list.GetProperty("page").GetInt32());
            Assert.AreEqual(20, list.GetProperty("size").GetInt32());
        }
        JsonElement far = await JsonAsync(host.SendAsync("GET", $"{Root}?page=2147483647&size=1000", Host.Moderator, null, Ct), 200, ["total", "page", "size", "items"]);
        Assert.AreEqual(0, far.GetProperty("items").GetArrayLength());
        await FailsAsync(host.SendAsync("GET", $"{Root}?period=2026", Host.Moderator, null, Ct), 400, "bad_request");
        await FailsAsync(host.SendAsync("GET", $"{Root}?status=paid", Host.Moderator, null, Ct), 400, "bad_request");

        // 标已结:凭证号必填。
        foreach (string body in (string[])
                 ["{}", """{"paymentRef":" "}""", """{"paymentRef":"a\nb"}""", $$"""{"paymentRef":"{{new string('x', 129)}}"}""",
                  $$"""{"paymentRef":"PAY-1","note":"{{new string('x', 501)}}"}"""])
        {
            await FailsAsync(SettleAsync(body), 400, "bad_request", body);
        }
        // 主键里的冒号,前端会转义成 %3A。
        JsonElement settled = await JsonAsync(
            host.PostAsync($"{Root}/{Uri.EscapeDataString(StatementId)}/settle", """{"paymentRef":" PAY-1 ","note":" "}""", Ct), 200, StatementFields);
        Assert.AreEqual("settled", settled.GetProperty("status").GetString());
        Assert.AreEqual("PAY-1", settled.GetProperty("paymentRef").GetString());
        Assert.AreEqual(JsonValueKind.Null, settled.GetProperty("settleNote").ValueKind);
        Assert.AreEqual(Host.Moderator, settled.GetProperty("settledBySubject").GetString());
        Assert.AreEqual("2026-02-01T01:00:00Z", settled.GetProperty("settledAt").GetString());
        await FailsAsync(SettleAsync("""{"paymentRef":"PAY-2"}"""), 409, "statement_already_settled");

        Task<HttpResponseMessage> SettleAsync(string body) => host.PostAsync($"{Root}/{StatementId}/settle", body, Ct);
    }

    // ---- 工具 ----

    private async Task<JsonElement> JsonAsync(Task<HttpResponseMessage> request, int statusCode, string[] fields, string? context = null)
    {
        using HttpResponseMessage response = await request;
        string text = await response.Content.ReadAsStringAsync(Ct);
        Assert.AreEqual(statusCode, (int)response.StatusCode, $"{context} {text}");
        JsonElement json = JsonElement.Parse(text);
        AssertFields(fields, json);
        return json;
    }

    private async Task FailsAsync(Task<HttpResponseMessage> request, int statusCode, string code, string? context = null)
    {
        JsonElement json = await JsonAsync(request, statusCode, ["error", "code"], context);
        Assert.AreEqual(code, json.GetProperty("code").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(json.GetProperty("error").GetString()));
    }

    private static void AssertFields(string[] expected, JsonElement json) =>
        Assert.AreEqual(string.Join(' ', expected), string.Join(' ', json.EnumerateObject().Select(p => p.Name)));

    /// <summary>只装了销售分成的最小宿主。登录换成「请求头里写谁就是谁」,时钟由用例拨。</summary>
    private sealed class Host : TimeProvider, IAsyncDisposable
    {
        public const string Moderator = "sub-mod";

        private WebApplication _app = null!;
        private HttpClient _client = null!;

        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;

        public static async Task<Host> StartAsync(SalesOptions options, MarketDbContext? db, CancellationToken cancellationToken)
        {
            Host host = new();
            // 不跟着本机的 ASPNETCORE_ENVIRONMENT 走:Development 会在建容器时就把全部服务的依赖验一遍,而没给库的用例里缺着库。
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
            builder.Services.AddSingleton<TimeProvider>(host);
            builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>("Test", null);
            builder.Services.AddAuthorizationBuilder().AddPolicy(MarketPolicies.Moderator,
                policy => policy.RequireAssertion(context => context.User.FindFirstValue("sub") == Moderator));
            builder.Services.AddSales(options);
            if (db is not null)
            {
                builder.Services.AddSingleton(db);
            }
            else if (options.Enabled)
            {
                builder.Services.Remove(builder.Services.Single(s => s.ImplementationType == typeof(SalesIndexInitializer)));
            }
            host._app = builder.Build();
            host._app.MapSales(options);
            await host._app.StartAsync(cancellationToken);
            // 不走系统代理:本机设了 HTTP_PROXY 的话,连自己都会绕出去。
            host._client = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(host._app.Urls.Single()) };
            return host;
        }

        public Task<HttpResponseMessage> PostAsync(string path, string body, CancellationToken cancellationToken) =>
            SendAsync("POST", path, Moderator, body, cancellationToken);

        public async Task<HttpResponseMessage> SendAsync(
            string method, string path, string? subject, string? body, CancellationToken cancellationToken)
        {
            using HttpRequestMessage request = new(new(method), path);
            if (subject is not null)
            {
                request.Headers.Add(HeaderAuthentication.Header, subject);
            }
            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }
            return await _client.SendAsync(request, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class HeaderAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Header = "X-Test-Subject";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(Request.Headers[Header].ToString() is { Length: > 0 } subject
                                ? AuthenticateResult.Success(new(new(new ClaimsIdentity([new("sub", subject)], Scheme.Name)), Scheme.Name))
                                : AuthenticateResult.NoResult());
    }
}
