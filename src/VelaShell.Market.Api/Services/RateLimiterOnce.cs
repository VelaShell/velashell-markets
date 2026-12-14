namespace VelaShell.Market.Api.Services;

/// <summary>
/// 幂等挂载限流中间件。多个功能(如销售上报与 API 密钥)都可能启用限流,
/// 若重复调用 <c>UseRateLimiter</c>,中间件会被装入管线两次导致每个请求扣双倍额度。
/// </summary>
public static class RateLimiterOnce
{
    private const string AppliedPropertyKey = "VelaShell.Market.Api.RateLimiterMiddlewareApplied";

    /// <summary>确保限流中间件在整个应用管线里至多挂载一次。</summary>
    public static WebApplication UseRateLimiterOnce(this WebApplication app)
    {
        IDictionary<string, object?> properties = ((IApplicationBuilder)app).Properties;
        if (properties.ContainsKey(AppliedPropertyKey))
        {
            return app;
        }
        properties[AppliedPropertyKey] = true;
        app.UseRateLimiter();
        return app;
    }
}
