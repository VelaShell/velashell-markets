using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using VelaShell.Market.Api.Options;

namespace VelaShell.Market.Api.Services.ApiKeys;

/// <summary>
/// <c>/api/publish/*</c>(上传除外)的限流策略:排在认证与授权之后,按 (keyId, 来源地址) 分区,固定一分钟窗口,不排队。
/// </summary>
public sealed class ApiKeyRateLimit(IOptions<ApiKeyOptions> options) : IRateLimiterPolicy<(string KeyId, string Address)>
{
    /// <summary>策略名。</summary>
    public const string PolicyName = "api-key";

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <inheritdoc />
    public RateLimitPartition<(string KeyId, string Address)> GetPartition(HttpContext httpContext)
    {
        string keyId = httpContext.User.FindFirstValue(ApiKeyDefaults.KeyIdClaim) ?? "";
        string address = httpContext.Connection.RemoteIpAddress?.ToString() ?? "";
        return RateLimitPartition.GetFixedWindowLimiter((keyId, address), _ => new()
        {
            PermitLimit = options.Value.RequestsPerMinute,
            Window = Window,
            QueueLimit = 0
        });
    }

    /// <inheritdoc />
    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => RejectAsync;

    private static async ValueTask RejectAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        TimeSpan wait = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter) ? retryAfter : Window;
        int seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        context.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await context.HttpContext.Response.WriteAsJsonAsync(
            new { error = $"请求过于频繁,请 {seconds} 秒后重试。", code = "rate_limited" },
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// <c>POST /api/publish/uploads</c> 的限流策略:只按 keyId 分区(一小时窗口),
/// 即使泄露的密钥从多个来源地址同时推送,总量也被单把密钥的配额封住。
/// </summary>
public sealed class ApiKeyPushRateLimit(IOptions<ApiKeyOptions> options) : IRateLimiterPolicy<string>
{
    /// <summary>策略名。</summary>
    public const string PolicyName = "api-key-push";

    private static readonly TimeSpan Window = TimeSpan.FromHours(1);

    /// <inheritdoc />
    public RateLimitPartition<string> GetPartition(HttpContext httpContext)
    {
        string keyId = httpContext.User.FindFirstValue(ApiKeyDefaults.KeyIdClaim) ?? "";
        return RateLimitPartition.GetFixedWindowLimiter(keyId, _ => new()
        {
            PermitLimit = options.Value.PushesPerHour,
            Window = Window,
            QueueLimit = 0
        });
    }

    /// <inheritdoc />
    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => RejectAsync;

    private static async ValueTask RejectAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        TimeSpan wait = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter) ? retryAfter : Window;
        int seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        context.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await context.HttpContext.Response.WriteAsJsonAsync(
            new { error = $"推送过于频繁,请 {seconds} 秒后重试。", code = "rate_limited" },
            cancellationToken).ConfigureAwait(false);
    }
}
