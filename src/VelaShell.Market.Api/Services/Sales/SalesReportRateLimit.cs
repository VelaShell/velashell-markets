using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using VelaShell.Market.Api.Endpoints;
using VelaShell.Market.Api.Options;

namespace VelaShell.Market.Api.Services.Sales;

/// <summary>
/// 上报端点的限流:按「插件 + 来源地址 + 公钥指纹」分开计数,固定一分钟一个窗口,超出返回 429 并说明多久后再来。
/// 端点是匿名的,验签又是其中最贵的一步,所以这道门要放在验签之前。
/// </summary>
public sealed class SalesReportRateLimit(IOptions<SalesOptions> options, TimeProvider time)
    : IRateLimiterPolicy<(string PluginId, string Address, string KeyId)>
{
    /// <summary>策略名。</summary>
    public const string PolicyName = "sales-report";

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <inheritdoc />
    public RateLimitPartition<(string PluginId, string Address, string KeyId)> GetPartition(HttpContext httpContext)
    {
        string pluginId = httpContext.Request.RouteValues[SalesReportEndpoints.PluginIdParameter] as string ?? "";
        // 反代之后的真实地址由 UseForwardedHeaders 还原,它必须排在限流之前。
        string address = httpContext.Connection.RemoteIpAddress?.ToString() ?? "";
        // 地址靠不住:隔了两层反代的话,所有来源看起来都是同一个。加上指纹,不知道它的人就占不到上报方的额度
        // —— 指纹不公开,猜不出来。只取写法合规的(恰好 16 位),不让人拿超长的头撑内存。
        string keyId = ReportCredentials.ReadKeyId(httpContext.Request.Headers) ?? "";
        return RateLimitPartition.GetFixedWindowLimiter((pluginId, address, keyId), _ => new()
        {
            PermitLimit = options.Value.ReportsPerMinute,
            Window = Window,
            // 不排队:让对方拿着 429 自己退避,比占着连接等强。
            QueueLimit = 0
        });
    }

    /// <inheritdoc />
    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => RejectAsync;

    private async ValueTask RejectAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        TimeSpan wait = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter) ? retryAfter : Window;
        int seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        context.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        await SalesReportEndpoints.ToHttpResult(
                SalesReportResult.Fail(SalesReportCode.RateLimited, $"上报太频繁,请 {seconds} 秒后重试。"), time.GetUtcNow())
            .ExecuteAsync(context.HttpContext).ConfigureAwait(false);
    }
}
