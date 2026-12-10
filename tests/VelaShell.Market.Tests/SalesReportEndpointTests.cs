using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// 上报端点的 HTTP 那一层:总开关、限体积、限流、严格 JSON、应答的形状。
///
/// 市场 API 完整起不来(启动时要连对象存储),所以起一个只装了销售分成的最小宿主;
/// 装配用的是 Program.cs 里同一对方法(<see cref="SalesFeature" />)。用真的 Kestrel 而不是内存宿主:
/// 限体积有一半是 Kestrel 做的。
/// </summary>
[TestClass]
public class SalesReportEndpointTests
{
    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    // ---- 总开关 ----

    [TestMethod]
    public async Task Disabled_NothingIsMountedExceptSettings()
    {
        await using Host host = await Host.StartAsync(new() { Enabled = false }, Ct);

        using HttpResponseMessage report = await host.SendAsync(TestReporter.Paid(), Ct);
        Assert.AreEqual(HttpStatusCode.NotFound, report.StatusCode);
        Assert.AreEqual(0, host.Ledger.OrderCount);

        using HttpResponseMessage settings = await host.Client.GetAsync("/api/me/sales/settings", Ct);
        Assert.AreEqual(HttpStatusCode.Unauthorized, settings.StatusCode, "设置端点关着也在,只是要登录");
    }

    /// <summary>关着时连服务都不注册:索引初始化器也在其中,没启用的功能不该往库里留东西。</summary>
    [TestMethod]
    public void Disabled_RegistersNoServices()
    {
        ServiceCollection services = new();
        // 关着时另外两个值写错也不该妨碍启动。
        services.AddSales(new() { Enabled = false, ReportsPerMinute = 0, ClockSkewSeconds = 0 });
        Assert.IsEmpty(services);
    }

    [TestMethod]
    public void Enabled_RegistersTheIndexInitializer()
    {
        ServiceCollection services = new();
        services.AddSales(new() { Enabled = true });
        Assert.IsTrue(services.Any(s => s.ImplementationType == typeof(SalesIndexInitializer)));
        Assert.IsTrue(services.Any(s => s.ServiceType == typeof(ISalesLedgerStore) && s.ImplementationType == typeof(SalesLedgerStore)));
    }

    [TestMethod]
    [DataRow(0, 300)]
    [DataRow(-1, 300)]
    [DataRow(120, 0)]
    public void Enabled_NonsenseLimitsFailAtStartup(int reportsPerMinute, int clockSkewSeconds) =>
        Assert.ThrowsExactly<InvalidOperationException>(() => new ServiceCollection().AddSales(
            new() { Enabled = true, ReportsPerMinute = reportsPerMinute, ClockSkewSeconds = clockSkewSeconds }));

    // ---- 应答的形状 ----

    [TestMethod]
    public async Task Success_HasExactlyTheContractFields()
    {
        await using Host host = await Host.StartAsync(Ct);
        host.Ledger.SetRate(1_234, DateTime.UtcNow.AddDays(-1));

        using HttpResponseMessage first = await host.SendAsync(TestReporter.Paid(amountMinor: 19_900), Ct);
        JsonElement recorded = await AssertJsonAsync(first, HttpStatusCode.OK, "status", "lineKey", "rateBps", "commissionMinor", "postedAt", "serverTime");
        Assert.AreEqual("recorded", recorded.GetProperty("status").GetString());
        Assert.AreEqual("sale", recorded.GetProperty("lineKey").GetString());
        Assert.AreEqual(1_234, recorded.GetProperty("rateBps").GetInt32());
        Assert.AreEqual(2_456, recorded.GetProperty("commissionMinor").GetInt64());
        Assert.AreEqual(host.Ledger.Order().CreatedAt, recorded.GetProperty("postedAt").GetDateTime());
        AssertRecentUtc(recorded.GetProperty("postedAt"));
        AssertRecentUtc(recorded.GetProperty("serverTime"));

        using HttpResponseMessage second = await host.SendAsync(TestReporter.Paid(amountMinor: 19_900), Ct);
        JsonElement duplicate = await AssertJsonAsync(second, HttpStatusCode.OK, "status", "lineKey", "rateBps", "commissionMinor", "postedAt", "serverTime");
        Assert.AreEqual("duplicate", duplicate.GetProperty("status").GetString());
        Assert.AreEqual(recorded.GetProperty("postedAt").GetRawText(), duplicate.GetProperty("postedAt").GetRawText());

        using HttpResponseMessage refund = await host.SendAsync(TestReporter.Refunded("refund-1", 9_900), Ct);
        JsonElement refunded = await AssertJsonAsync(refund, HttpStatusCode.OK, "status", "lineKey", "rateBps", "commissionMinor", "postedAt", "serverTime");
        Assert.AreEqual("refund:refund-1", refunded.GetProperty("lineKey").GetString());
        Assert.AreEqual(-1_222, refunded.GetProperty("commissionMinor").GetInt64());
    }

    [TestMethod]
    public async Task Failure_HasExactlyTheContractFields()
    {
        await using Host host = await Host.StartAsync(Ct);
        await host.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct);

        // 每个码都经过真实请求走一遍,确认它没有在 HTTP 这一层变样(409、424 之类没有被谁改写)。
        await Expect(400, "bad_request", false, host.Request(TestReporter.Utf8("{}")));
        await Expect(409, "amount_conflict", false, host.Request(TestReporter.Paid(amountMinor: 1_001)));
        await Expect(422, "refund_exceeds_sale", false, host.Request(TestReporter.Refunded("refund-1", 1_001)));
        await Expect(422, "currency_mismatch", false, host.Request(TestReporter.Refunded("refund-1", 1, currency: "USD")));
        await Expect(424, "sale_not_found", true, host.Request(TestReporter.Refunded("refund-1", 1, orderRef: "nope")));

        host.Ledger.Change(o => o.VoidedAt = DateTime.UtcNow);
        await Expect(409, "order_voided", false, host.Request(TestReporter.Paid(amountMinor: 1_000)));

        await Expect(401, "key_unknown", true, host.Request(TestReporter.Paid(), "example.other-plugin"));
        host.Ledger.Plugins.Clear();
        await Expect(404, "plugin_not_found", true, host.Request(TestReporter.Paid()));
        host.Ledger.Reporters[host.Reporter.Key.KeyId].Status = SalesReporterStatus.Revoked;
        await Expect(401, "key_revoked", true, host.Request(TestReporter.Paid()));

        async Task Expect(int statusCode, string code, bool retryable, HttpRequestMessage request)
        {
            using HttpResponseMessage response = await host.Client.SendAsync(request, Ct);
            await AssertFailureAsync(response, statusCode, code, retryable);
        }
    }

    // ---- 签名头 ----

    [TestMethod]
    [DataRow(ReportCredentials.KeyIdHeader)]
    [DataRow(ReportCredentials.TimestampHeader)]
    [DataRow(ReportCredentials.SignatureHeader)]
    public async Task SignatureHeader_MissingOrMalformedOrRepeated_Is401(string header)
    {
        await using Host host = await Host.StartAsync(Ct);

        HttpRequestMessage missing = host.Request(TestReporter.Paid());
        missing.Headers.Remove(header);
        await AssertFailureAsync(await host.Client.SendAsync(missing, Ct), 401, "signature_invalid", true);

        HttpRequestMessage malformed = host.Request(TestReporter.Paid());
        malformed.Headers.Remove(header);
        malformed.Headers.TryAddWithoutValidation(header, "!!");
        await AssertFailureAsync(await host.Client.SendAsync(malformed, Ct), 401, "signature_invalid", true);

        Assert.AreEqual(0, host.Ledger.OrderCount);
    }

    /// <summary>同一个头出现两次,两次的值还都对,也不收。HttpClient 会把它们并成一个,所以手写原始请求。</summary>
    [TestMethod]
    public async Task SignatureHeader_SentTwice_Is401()
    {
        await using Host host = await Host.StartAsync(Ct);
        byte[] body = TestReporter.Paid();
        (string keyId, string timestamp, string signature) = host.Reporter.Sign(body, DateTimeOffset.UtcNow);
        string head = $"""
                       POST /api/plugins/{TestReporter.PluginId}/sales/events HTTP/1.1
                       Host: localhost
                       Connection: close
                       Content-Length: {body.Length}
                       {ReportCredentials.KeyIdHeader}: {keyId}
                       {ReportCredentials.KeyIdHeader}: {keyId}
                       {ReportCredentials.TimestampHeader}: {timestamp}
                       {ReportCredentials.SignatureHeader}: {signature}


                       """.ReplaceLineEndings("\r\n");

        string response = await host.SendRawAsync([.. Encoding.ASCII.GetBytes(head), .. body], Ct);

        Assert.StartsWith("HTTP/1.1 401", response);
        Assert.Contains("signature_invalid", response);
        Assert.AreEqual(0, host.Ledger.OrderCount);
    }

    // ---- 严格 JSON ----

    [TestMethod]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"order-1","amountMinor":1,"currency":"CNY","occurredAt":1760000000,"email":"a@example.com"}""")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"order-1","amountMinor":1,"currency":"CNY","occurredAt":1760000000,}""")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"order-1","amountMinor":"1","currency":"CNY","occurredAt":1760000000}""")]
    [DataRow("")]
    public async Task StrictJson_AnythingOutsideTheContractIs400(string body)
    {
        await using Host host = await Host.StartAsync(Ct);

        using HttpResponseMessage response = await host.SendAsync(TestReporter.Utf8(body), Ct);

        await AssertFailureAsync(response, 400, "bad_request", false);
        Assert.AreEqual(0, host.Ledger.OrderCount);
    }

    /// <summary>验签与解析都对收到的原始字节做,所以多余的空白、转义写法都不影响;Content-Type 也不看。</summary>
    [TestMethod]
    public async Task Body_IsVerifiedAsReceived()
    {
        await using Host host = await Host.StartAsync(Ct);
        byte[] body = TestReporter.Utf8(
            "\r\n { \"sku\" : null ,\t\"eventId\":\"\\u0065\", \"type\":\"paid\", \"orderRef\":\"order-1\", \"amountMinor\":1, \"currency\":\"CNY\", \"occurredAt\":1760000000 } \n");
        HttpRequestMessage request = host.Request(body);
        request.Content!.Headers.ContentType = MediaTypeHeaderValue.Parse("text/plain");

        using HttpResponseMessage response = await host.Client.SendAsync(request, Ct);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("e", host.Ledger.Order().Lines[0].EventId);
    }

    // ---- 限体积 ----

    /// <summary>恰好 16 KiB 可以,多一个字节就不行;带不带 Content-Length 都一样。</summary>
    [TestMethod]
    [DataRow(16 * 1024, false, true)]
    [DataRow(16 * 1024, true, true)]
    [DataRow(16 * 1024 + 1, false, false)]
    [DataRow(16 * 1024 + 1, true, false)]
    [DataRow(1024 * 1024, false, false)]
    public async Task Body_IsLimitedTo16KiB(int length, bool chunked, bool accepted)
    {
        await using Host host = await Host.StartAsync(Ct);
        byte[] body = [.. TestReporter.Paid(), .. Enumerable.Repeat((byte)' ', length - TestReporter.Paid().Length)];
        Assert.HasCount(length, body);
        HttpRequestMessage request = host.Request(body);
        // 先问再传:否则服务器不等收完就回 413 关连接,客户端看到的可能是「连接被重置」。
        request.Headers.ExpectContinue = true;
        if (chunked)
        {
            request.Headers.TransferEncodingChunked = true;
            request.Content!.Headers.ContentLength = null;
        }

        using HttpResponseMessage response = await host.Client.SendAsync(request, Ct);

        if (accepted)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(1, host.Ledger.OrderCount);
        }
        else
        {
            await AssertFailureAsync(response, 413, "body_too_large", false);
            Assert.AreEqual(0, host.Ledger.OrderCount);
        }
    }

    /// <summary>
    /// 不说多长、一直传:服务器中途就不收了。这时应答能不能送到要看连接断在哪一刻,
    /// 但送到的只能是 413,账本里也什么都不能有。
    /// </summary>
    [TestMethod]
    public async Task Body_EndlessChunks_AreCutOff()
    {
        await using Host host = await Host.StartAsync(Ct);
        HttpRequestMessage request = host.Request([.. TestReporter.Paid(), .. Enumerable.Repeat((byte)' ', 1024 * 1024)]);
        request.Headers.TransferEncodingChunked = true;
        request.Content!.Headers.ContentLength = null;

        try
        {
            await AssertFailureAsync(await host.Client.SendAsync(request, Ct), 413, "body_too_large", false);
        }
        catch (HttpRequestException)
        {
            // 连接在应答送到之前就断了。
        }
        Assert.AreEqual(0, host.Ledger.OrderCount);
    }

    /// <summary>体积限制只该落在上报端点上:别的端点(尤其是上传)收多大不归它管。</summary>
    [TestMethod]
    public async Task BodyLimit_DoesNotAffectOtherEndpoints()
    {
        await using Host host = await Host.StartAsync(Ct);

        using HttpResponseMessage response = await host.Client.PostAsync("/other", new ByteArrayContent(new byte[64 * 1024]), Ct);

        Assert.AreEqual("65536", await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>传到一半断开:不能按服务器默认的 400 处理,契约里 400 是「放弃」。</summary>
    [TestMethod]
    public async Task Body_CutShort_IsRetryable()
    {
        await using Host host = await Host.StartAsync(Ct);
        byte[] body = TestReporter.Paid();
        (string keyId, string timestamp, string signature) = host.Reporter.Sign(body, DateTimeOffset.UtcNow);
        // 块长度写坏:服务器读请求体时报错,而连接还在,应答能送回来。
        string head = $"""
                       POST /api/plugins/{TestReporter.PluginId}/sales/events HTTP/1.1
                       Host: localhost
                       Connection: close
                       Transfer-Encoding: chunked
                       {ReportCredentials.KeyIdHeader}: {keyId}
                       {ReportCredentials.TimestampHeader}: {timestamp}
                       {ReportCredentials.SignatureHeader}: {signature}

                       zz

                       """.ReplaceLineEndings("\r\n");

        string response = await host.SendRawAsync(Encoding.ASCII.GetBytes(head), Ct);

        Assert.StartsWith("HTTP/1.1 408", response);
        Assert.Contains("\"retryable\":true", response);
    }

    // ---- 限流 ----

    [TestMethod]
    public async Task RateLimit_TurnsAwayTheExcessWith429()
    {
        await using Host host = await Host.StartAsync(new() { Enabled = true, ReportsPerMinute = 3 }, Ct);
        for (int i = 0; i < 3; i++)
        {
            using HttpResponseMessage allowed = await host.SendAsync(TestReporter.Paid($"order-{i}"), Ct);
            Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        }

        using HttpResponseMessage response = await host.SendAsync(TestReporter.Paid("order-3"), Ct);

        await AssertFailureAsync(response, 429, "rate_limited", true);
        double? wait = response.Headers.RetryAfter?.Delta?.TotalSeconds;
        Assert.IsNotNull(wait, "429 必须带 Retry-After");
        Assert.IsTrue(wait is >= 1 and <= 60, $"Retry-After = {wait}");
        Assert.AreEqual(3, host.Ledger.OrderCount, "被限流的那一条不该入账");

        // 各插件各算各的:一个插件报爆了,不连累别的插件。
        await AssertFailureAsync(await host.Client.SendAsync(host.Request(TestReporter.Paid(), "example.other-plugin"), Ct), 401, "key_unknown", true);
        // 别的端点不受影响。
        using HttpResponseMessage other = await host.Client.PostAsync("/other", new ByteArrayContent([1]), Ct);
        Assert.AreEqual(HttpStatusCode.OK, other.StatusCode);
    }

    /// <summary>验签失败的也算次数 —— 限流挡的正是这种。</summary>
    [TestMethod]
    public async Task RateLimit_CountsUnsignedRequestsToo()
    {
        await using Host host = await Host.StartAsync(new() { Enabled = true, ReportsPerMinute = 2 }, Ct);
        string path = $"/api/plugins/{TestReporter.PluginId}/sales/events";
        for (int i = 0; i < 2; i++)
        {
            await AssertFailureAsync(await host.Client.PostAsync(path, new ByteArrayContent([]), Ct), 401, "signature_invalid", true);
        }

        await AssertFailureAsync(await host.Client.PostAsync(path, new ByteArrayContent([]), Ct), 429, "rate_limited", true);
    }

    /// <summary>
    /// 隔了两层反代时,所有来源看起来都是同一个地址。外人拿不签名(或乱写指纹)的请求刷满额度,
    /// 不能连累正常的上报方。
    /// </summary>
    [TestMethod]
    public async Task RateLimit_StrangersCannotUseUpTheReportersQuota()
    {
        await using Host host = await Host.StartAsync(new() { Enabled = true, ReportsPerMinute = 2 }, Ct);
        for (int i = 0; i < 3; i++)
        {
            // 指纹缺失、写法不对、超长,都算在同一个「没有指纹」的额度里。
            HttpRequestMessage stranger = host.Request(TestReporter.Paid());
            stranger.Headers.Remove(ReportCredentials.KeyIdHeader);
            if (i > 0)
            {
                stranger.Headers.TryAddWithoutValidation(ReportCredentials.KeyIdHeader, new string('a', i == 1 ? 15 : 4_000));
            }
            using HttpResponseMessage response = await host.Client.SendAsync(stranger, Ct);
            Assert.AreEqual(i < 2 ? HttpStatusCode.Unauthorized : HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        for (int i = 0; i < 2; i++)
        {
            using HttpResponseMessage response = await host.SendAsync(TestReporter.Paid(), Ct);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }
        using HttpResponseMessage excess = await host.SendAsync(TestReporter.Paid(), Ct);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, excess.StatusCode, "上报方自己仍受限");
    }

    /// <summary>超长的插件 id 连路由都不进:限流给每个没见过的 id 建一个计数器,不限长就能被拿来撑内存。</summary>
    [TestMethod]
    public async Task PluginId_TooLong_Is404_AndNeverReachesTheRateLimiter()
    {
        await using Host host = await Host.StartAsync(new() { Enabled = true, ReportsPerMinute = 1 }, Ct);

        Assert.AreEqual(HttpStatusCode.Unauthorized, await PostAsync(128));
        Assert.AreEqual(HttpStatusCode.TooManyRequests, await PostAsync(128), "恰好 128 个字符的照常受理、照常限流");
        Assert.AreEqual(HttpStatusCode.NotFound, await PostAsync(129));
        Assert.AreEqual(HttpStatusCode.NotFound, await PostAsync(129));

        async Task<HttpStatusCode> PostAsync(int length)
        {
            using HttpResponseMessage response = await host.Client.PostAsync(
                $"/api/plugins/{new string('a', length)}/sales/events", new ByteArrayContent([]), Ct);
            return response.StatusCode;
        }
    }

    /// <summary>分区用的是还原转发头之后的地址:反代后面两个不同来源不能算成同一个。</summary>
    [TestMethod]
    public async Task RateLimit_IsPerRemoteAddress()
    {
        await using Host host = await Host.StartAsync(new() { Enabled = true, ReportsPerMinute = 1 }, Ct);

        Assert.AreEqual(HttpStatusCode.OK, await From("203.0.113.1", "order-1"));
        Assert.AreEqual(HttpStatusCode.TooManyRequests, await From("203.0.113.1", "order-2"));
        Assert.AreEqual(HttpStatusCode.OK, await From("203.0.113.2", "order-3"));

        async Task<HttpStatusCode> From(string address, string orderRef)
        {
            HttpRequestMessage request = host.Request(TestReporter.Paid(orderRef));
            request.Headers.Add("X-Forwarded-For", address);
            using HttpResponseMessage response = await host.Client.SendAsync(request, Ct);
            return response.StatusCode;
        }
    }

    // ---- 全链路 ----

    /// <summary>端点到真库走一遍:同一条销售并发上报 20 次只记一次,接着退款。</summary>
    [TestMethod]
    public async Task EndToEnd_AgainstRealMongo()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        await using Host host = await Host.StartAsync(new() { Enabled = true }, Ct, mongo.Db);
        await mongo.Db.Plugins.InsertOneAsync(
            new() { Id = TestReporter.PluginId, OwnerSubject = "sub-owner", DisplayName = "Sample" }, cancellationToken: Ct);
        await mongo.Db.SalesReporters.InsertOneAsync(host.Reporter.Registration(), cancellationToken: Ct);
        await mongo.Db.SalesRates.InsertManyAsync(host.Ledger.Rates, cancellationToken: Ct);

        string[] statuses = await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            using HttpResponseMessage response = await host.SendAsync(TestReporter.Paid(), Ct);
            JsonElement json = await AssertJsonAsync(response, HttpStatusCode.OK, "status", "lineKey", "rateBps", "commissionMinor", "postedAt", "serverTime");
            return json.GetProperty("status").GetString()!;
        }));
        Assert.AreEqual(1, statuses.Count(s => s == "recorded"));
        Assert.AreEqual(19, statuses.Count(s => s == "duplicate"));

        using HttpResponseMessage refund = await host.SendAsync(TestReporter.Refunded(), Ct);
        Assert.AreEqual(HttpStatusCode.OK, refund.StatusCode);

        SalesOrder order = await mongo.Db.SalesOrders.Find(_ => true).SingleAsync(Ct);
        Assert.HasCount(2, order.Lines);
    }

    // ---- 工具 ----

    private async Task<JsonElement> AssertJsonAsync(HttpResponseMessage response, HttpStatusCode status, params string[] fields)
    {
        string text = await response.Content.ReadAsStringAsync(Ct);
        Assert.AreEqual(status, response.StatusCode, text);
        JsonElement json = JsonElement.Parse(text);
        Assert.AreEqual(string.Join(' ', fields), string.Join(' ', json.EnumerateObject().Select(p => p.Name)));
        return json;
    }

    private async Task AssertFailureAsync(HttpResponseMessage response, int statusCode, string code, bool retryable)
    {
        using (response)
        {
            JsonElement json = await AssertJsonAsync(response, (HttpStatusCode)statusCode, "error", "code", "retryable", "serverTime");
            Assert.AreEqual(code, json.GetProperty("code").GetString());
            Assert.AreEqual(retryable, json.GetProperty("retryable").GetBoolean());
            Assert.IsFalse(string.IsNullOrWhiteSpace(json.GetProperty("error").GetString()));
            AssertRecentUtc(json.GetProperty("serverTime"));
        }
    }

    private static void AssertRecentUtc(JsonElement value)
    {
        Assert.EndsWith("Z", value.GetString(), "时间必须写明是 UTC");
        Assert.IsLessThan(60, Math.Abs((DateTime.UtcNow - value.GetDateTime()).TotalSeconds));
    }

    /// <summary>只装了销售分成的最小宿主。</summary>
    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private Host(WebApplication app, FakeSalesLedger ledger)
        {
            _app = app;
            Ledger = ledger;
            Ledger.Register(Reporter);
            // 不走系统代理:本机设了 HTTP_PROXY 的话,连自己都会绕出去。
            Client = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(app.Urls.Single()) };
        }

        public FakeSalesLedger Ledger { get; }

        public TestReporter Reporter { get; } = new();

        public HttpClient Client { get; }

        public static Task<Host> StartAsync(CancellationToken cancellationToken) => StartAsync(new() { Enabled = true }, cancellationToken);

        /// <summary>不给 <paramref name="db" /> 就用内存账本。</summary>
        public static async Task<Host> StartAsync(SalesOptions options, CancellationToken cancellationToken, MarketDbContext? db = null)
        {
            // 不跟着本机的 ASPNETCORE_ENVIRONMENT 走:Development 会在建容器时就把全部服务的依赖验一遍,而没给库的用例里缺着库。
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
            builder.Services.AddAuthorization();
            builder.Services.AddSales(options);

            FakeSalesLedger ledger = new();
            if (options.Enabled && db is null)
            {
                // 没有库,两个要连库的都换掉。管理与查询的服务在这里用不到,给一个连不上的库,只为让它们装配得起来。
                builder.Services.AddMongoContext<MarketDbContext>(SalesApiHost.OfflineMongo);
                builder.Services.RemoveAll<ISalesLedgerStore>();
                builder.Services.AddSingleton<ISalesLedgerStore>(ledger);
                builder.Services.Remove(builder.Services.Single(s => s.ImplementationType == typeof(SalesIndexInitializer)));
            }
            else if (db is not null)
            {
                builder.Services.AddSingleton(db);
            }

            WebApplication app = builder.Build();
            app.UseForwardedHeaders(new()
            {
                ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor,
                KnownProxies = { },
                KnownIPNetworks = { }
            });
            app.MapPost("/other", async (HttpRequest request) =>
            {
                using MemoryStream copy = new();
                await request.Body.CopyToAsync(copy);
                return copy.Length.ToString();
            });
            app.MapSales(options);
            await app.StartAsync(cancellationToken);
            return new(app, ledger);
        }

        /// <summary>如实签好的请求。</summary>
        public HttpRequestMessage Request(byte[] body, string pluginId = TestReporter.PluginId)
        {
            (string keyId, string timestamp, string signature) = Reporter.Sign(body, DateTimeOffset.UtcNow, pluginId);
            HttpRequestMessage request = new(HttpMethod.Post, $"/api/plugins/{pluginId}/sales/events") { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new("application/json");
            request.Headers.Add(ReportCredentials.KeyIdHeader, keyId);
            request.Headers.Add(ReportCredentials.TimestampHeader, timestamp);
            request.Headers.Add(ReportCredentials.SignatureHeader, signature);
            return request;
        }

        public async Task<HttpResponseMessage> SendAsync(byte[] body, CancellationToken cancellationToken)
        {
            using HttpRequestMessage request = Request(body);
            return await Client.SendAsync(request, cancellationToken);
        }

        /// <summary>直接往连接里写原始字节,读到对方关连接为止。</summary>
        public async Task<string> SendRawAsync(byte[] request, CancellationToken cancellationToken)
        {
            using TcpClient tcp = new();
            await tcp.ConnectAsync(IPAddress.Loopback, Client.BaseAddress!.Port, cancellationToken);
            NetworkStream stream = tcp.GetStream();
            await stream.WriteAsync(request, cancellationToken);
            using StreamReader reader = new(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync(cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
            Reporter.Dispose();
        }
    }
}
