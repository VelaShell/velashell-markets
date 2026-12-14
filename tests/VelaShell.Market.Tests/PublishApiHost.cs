using System.Net;
using System.Net.Http.Headers;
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
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Infrastructure.Persistence;
using VelaShell.Market.Infrastructure.Scanning;
using VelaShell.Market.Infrastructure.Storage;

namespace VelaShell.Market.Tests;

/// <summary>
/// 装配了 API 密钥与发布端点的最小测试宿主,供 M3–M7 复用。
/// 默认认证方案是读 <c>X-Test-Subject</c> 的 <c>test</c> 方案,与生产中「默认方案(用户)与 ApiKey 方案互相隔离」一致。
/// </summary>
internal sealed class PublishApiHost : IAsyncDisposable
{
    /// <summary>审核员主体。</summary>
    public const string Moderator = SalesApiHost.Moderator;

    /// <summary>插件所有者主体。</summary>
    public const string Owner = SalesApiHost.Owner;

    /// <summary>另一位已登录用户主体。</summary>
    public const string Stranger = SalesApiHost.Stranger;

    private const string SubjectHeader = "X-Test-Subject";

    private readonly WebApplication _app;
    private readonly HttpClient _client;

    private PublishApiHost(WebApplication app, MemoryS3 s3, PackageStorage storage, ScanQueue queue, LogCaptureProvider logs)
    {
        _app = app;
        S3 = s3;
        Storage = storage;
        Queue = queue;
        Logs = logs;
        _client = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(app.Urls.Single()) };
    }

    /// <summary>内存对象存储(隔离桶与正式桶)。</summary>
    public MemoryS3 S3 { get; }

    /// <summary>封装内存 S3 的存储服务。</summary>
    public PackageStorage Storage { get; }

    /// <summary>入队后的待扫描队列。</summary>
    public ScanQueue Queue { get; }

    /// <summary>请求期间全量日志捕获器。</summary>
    public LogCaptureProvider Logs { get; }

    /// <summary>已挂载的全部端点:HTTP 方法与路由模板。</summary>
    public IReadOnlyList<(HttpMethod Method, string Route)> Routes =>
    [
        .. ((IEndpointRouteBuilder)_app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => e.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods
                              .Select(m => (HttpMethod.Parse(m), "/" + e.RoutePattern.RawText!.Trim('/'))))
    ];

    /// <summary>启动最小测试宿主。</summary>
    public static async Task<PublishApiHost> StartAsync(
        CancellationToken cancellationToken,
        IApiKeyStore? keyStore = null,
        MarketDbContext? db = null,
        ApiKeyOptions? options = null,
        TimeProvider? time = null,
        Action<IServiceCollection>? configureServices = null,
        Action<WebApplication>? configureApp = null)
    {
        options ??= new() { Enabled = true };
        LogCaptureProvider logs = new();
        MemoryS3 s3 = MemoryS3.Create(out PackageStorage storage);
        ScanQueue queue = new();

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddSingleton(Options.Create(options));
        builder.Services.AddSingleton(time ?? TimeProvider.System);
        builder.Services.AddSingleton(storage);
        builder.Services.AddSingleton(queue);
        builder.Services.AddSingleton(Options.Create(new MarketAuthOptions { ModeratorSubjects = [Moderator] }));
        builder.Services.AddAuthorizationBuilder().AddPolicy(MarketPolicies.Moderator, policy =>
            policy.RequireAssertion(c => c.User.Identity?.IsAuthenticated == true && c.User.FindFirst("sub")?.Value == Moderator));
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>("test", null);

        if (db is null)
        {
            builder.Services.AddMongoContext<MarketDbContext>(SalesApiHost.OfflineMongo);
        }
        else
        {
            builder.Services.AddSingleton(db);
        }

        builder.Services.AddApiKeys(options);
        foreach (ServiceDescriptor initializer in builder.Services.Where(s => s.ImplementationType == typeof(ApiKeyIndexInitializer)).ToList())
        {
            builder.Services.Remove(initializer);
        }
        if (keyStore is not null)
        {
            foreach (ServiceDescriptor existing in builder.Services.Where(s => s.ServiceType == typeof(IApiKeyStore)).ToList())
            {
                builder.Services.Remove(existing);
            }
            builder.Services.AddSingleton(keyStore);
        }
        configureServices?.Invoke(builder.Services);

        WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapApiKeys(options);
        configureApp?.Invoke(app);
        await app.StartAsync(cancellationToken);
        return new(app, s3, storage, queue, logs);
    }

    /// <summary>发送 HTTP 请求,可指定原始 Authorization 头、测试用户主体、User-Agent 与 JSON 或自定义内容体。</summary>
    public async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        CancellationToken cancellationToken,
        string? authorization = null,
        string? subject = null,
        object? jsonBody = null,
        HttpContent? content = null,
        string? userAgent = null)
    {
        using HttpRequestMessage request = new(method, path);
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }
        if (subject is not null)
        {
            request.Headers.Add(SubjectHeader, subject);
        }
        if (userAgent is not null)
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }
        if (content is not null)
        {
            request.Content = content;
        }
        else if (jsonBody is not null)
        {
            request.Content = JsonContent.Create(jsonBody, jsonBody.GetType());
        }
        return await _client.SendAsync(request, cancellationToken);
    }

    /// <summary>用 API 密钥发起请求。</summary>
    public Task<HttpResponseMessage> SendWithKeyAsync(
        string apiKey, HttpMethod method, string path, CancellationToken cancellationToken,
        object? jsonBody = null, HttpContent? content = null, string? userAgent = null) =>
        SendAsync(method, path, cancellationToken, authorization: $"Bearer {apiKey}",
            jsonBody: jsonBody, content: content, userAgent: userAgent);

    /// <summary>用已登录测试用户主体发起请求。</summary>
    public Task<HttpResponseMessage> SendAsUserAsync(
        string? subject, HttpMethod method, string path, CancellationToken cancellationToken,
        object? jsonBody = null, HttpContent? content = null) =>
        SendAsync(method, path, cancellationToken, subject: subject, jsonBody: jsonBody, content: content);

    /// <summary>断言状态码并解析 JSON 应答体(空体返回默认值)。</summary>
    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode expected, CancellationToken cancellationToken)
    {
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.AreEqual(expected, response.StatusCode, $"HTTP {(int)response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonElement.Parse(text);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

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

/// <summary>捕获测试宿主中所有类目的日志文本,供断言「日志含 keyId 但不含 secret/哈希」。</summary>
internal sealed class LogCaptureProvider : ILoggerProvider
{
    private readonly Lock _gate = new();
    private readonly StringBuilder _buffer = new();

    public string Text
    {
        get
        {
            lock (_gate)
            {
                return _buffer.ToString();
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

    public void Dispose() { }

    private void Append(string line)
    {
        lock (_gate)
        {
            _buffer.AppendLine(line);
        }
    }

    private sealed class Sink(LogCaptureProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            owner.Append($"[{logLevel}] {category}: {formatter(state, exception)}");
            if (exception is not null)
            {
                owner.Append(exception.ToString());
            }
        }
    }
}
