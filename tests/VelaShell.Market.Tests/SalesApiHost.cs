using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// 只装了销售分成的最小宿主,能以任意身份登录:审核台与归属人那些端点用它测。
/// 装配用的是 Program.cs 里同一对方法(<see cref="SalesFeature" />)。
/// </summary>
internal sealed class SalesApiHost : IAsyncDisposable
{
    /// <summary>审核员。</summary>
    public const string Moderator = "sub-mod";

    /// <summary>插件归属人。</summary>
    public const string Owner = "sub-owner";

    /// <summary>登录了、但与这个插件无关的人。</summary>
    public const string Stranger = "sub-stranger";

    /// <summary>一个连不上的库:只为让依赖它的服务装配得起来。真的去碰它会很快失败。</summary>
    public const string OfflineMongo = "mongodb://127.0.0.1:1/offline?serverSelectionTimeoutMS=300";

    private const string SubjectHeader = "X-Test-Subject";

    private readonly WebApplication _app;
    private readonly HttpClient _client;

    private SalesApiHost(WebApplication app)
    {
        _app = app;
        // 不走系统代理:本机设了 HTTP_PROXY 的话,连自己都会绕出去。
        _client = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(app.Urls.Single()) };
    }

    /// <summary>挂上来的全部端点:方法与路由模板。</summary>
    public IReadOnlyList<(HttpMethod Method, string Route)> Routes =>
    [
        .. ((IEndpointRouteBuilder)_app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => e.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods
                              .Select(m => (HttpMethod.Parse(m), "/" + e.RoutePattern.RawText!.Trim('/'))))
    ];

    /// <param name="db">真库;不给就连到一个不存在的地址 —— 只能测到不了库的那些(鉴权、入参)。</param>
    /// <param name="options">配置;不给就是启用。</param>
    /// <param name="configure">最后改一遍注册,例如换上假的查询。</param>
    /// <param name="cancellationToken">取消。</param>
    public static async Task<SalesApiHost> StartAsync(MarketDbContext? db, CancellationToken cancellationToken,
        SalesOptions? options = null, Action<IServiceCollection>? configure = null)
    {
        options ??= new() { Enabled = true };
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(Options.Create(options));
        builder.Services.AddSingleton(TimeProvider.System);
        // 以下两段与 Program.cs 同一口径:审核员是一份名单,不是令牌里的角色。
        builder.Services.AddSingleton(Options.Create(new MarketAuthOptions { ModeratorSubjects = [Moderator] }));
        builder.Services.AddAuthorizationBuilder().AddPolicy(MarketPolicies.Moderator, policy =>
            policy.RequireAssertion(c => c.User.Identity?.IsAuthenticated == true && c.User.FindFirst("sub")?.Value == Moderator));
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>("test", null);
        if (db is null)
        {
            builder.Services.AddMongoContext<MarketDbContext>(OfflineMongo);
        }
        else
        {
            builder.Services.AddSingleton(db);
        }
        builder.Services.AddSales(options);
        foreach (ServiceDescriptor initializer in builder.Services.Where(s => s.ImplementationType == typeof(SalesIndexInitializer)).ToList())
        {
            builder.Services.Remove(initializer);
        }
        configure?.Invoke(builder.Services);

        WebApplication app = builder.Build();
        app.MapSales(options);
        await app.StartAsync(cancellationToken);
        return new(app);
    }

    /// <param name="subject">以谁的身份;null = 不登录。</param>
    /// <param name="method">方法。</param>
    /// <param name="path">路径与查询串。</param>
    /// <param name="cancellationToken">取消。</param>
    /// <param name="body">请求体,按 JSON 发。</param>
    public async Task<HttpResponseMessage> SendAsync(
        string? subject, HttpMethod method, string path, CancellationToken cancellationToken, object? body = null)
    {
        using HttpRequestMessage request = new(method, path);
        if (subject is not null)
        {
            request.Headers.Add(SubjectHeader, subject);
        }
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }
        return await _client.SendAsync(request, cancellationToken);
    }

    /// <summary>发一次,核对状态码,返回应答体(没有则为默认值)。</summary>
    public async Task<JsonElement> ExpectAsync(
        HttpStatusCode status, string? subject, HttpMethod method, string path, CancellationToken cancellationToken, object? body = null)
    {
        using HttpResponseMessage response = await SendAsync(subject, method, path, cancellationToken, body);
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.AreEqual(status, response.StatusCode, $"{method} {path}({subject ?? "未登录"}):{text}");
        return text.Length == 0 ? default : JsonElement.Parse(text);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    /// <summary>请求头里写谁就是谁。</summary>
    private sealed class HeaderAuthentication(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? subject = Request.Headers[SubjectHeader];
            return Task.FromResult(subject is null
                ? AuthenticateResult.NoResult()
                : AuthenticateResult.Success(new(new(new ClaimsIdentity([new("sub", subject)], "test")), "test")));
        }
    }
}

/// <summary>固定的时钟。</summary>
internal sealed class SalesClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>把日志收起来看。</summary>
internal sealed class SalesLogCapture<T> : ILogger<T>
{
    private readonly StringBuilder _text = new();

    public string Text
    {
        get
        {
            lock (_text)
            {
                return _text.ToString();
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_text)
        {
            _text.AppendLine(formatter(state, exception));
        }
    }
}

/// <summary>直接放进库里的订单。</summary>
internal static class SalesTestOrders
{
    /// <summary>一张只有销售行的订单,比例 10%。</summary>
    public static SalesOrder Paid(string orderRef, long grossMinor = 1_000, string currency = "CNY",
        DateTime? postedAt = null, string pluginId = TestReporter.PluginId)
    {
        DateTime at = postedAt ?? new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        long commission = SalesMath.Commission(grossMinor, 1_000);
        return new()
        {
            Id = SalesOrder.MakeId(pluginId, orderRef),
            PluginId = pluginId,
            OrderRef = orderRef,
            Currency = currency,
            GrossMinor = grossMinor,
            RateBps = 1_000,
            CommissionMinor = commission,
            Sku = "pro-yearly",
            CreatedAt = at,
            Lines =
            [
                new()
                {
                    Key = SalesLine.SaleKey,
                    Kind = SalesLineKind.Sale,
                    AmountMinor = grossMinor,
                    CommissionMinor = commission,
                    OccurredAt = at.AddSeconds(-5),
                    PostedAt = at,
                    KeyId = "0123456789abcdef",
                    EventId = $"{orderRef}:paid"
                }
            ]
        };
    }
}

/// <summary>应答形状的断言。</summary>
internal static class SalesJson
{
    /// <summary>字段必须恰好是这几个、按这个顺序。</summary>
    public static void AssertFields(JsonElement json, params string[] fields) =>
        Assert.AreEqual(string.Join(' ', fields), string.Join(' ', json.EnumerateObject().Select(p => p.Name)));

    /// <summary>时间写明是 UTC,返回它。</summary>
    public static DateTime Utc(JsonElement json)
    {
        Assert.EndsWith("Z", json.GetString(), "时间必须写明是 UTC");
        return json.GetDateTime();
    }
}
