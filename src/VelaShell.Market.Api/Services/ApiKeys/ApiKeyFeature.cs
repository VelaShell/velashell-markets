using Microsoft.AspNetCore.Authentication;
using VelaShell.Market.Api.Endpoints;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Services.ApiKeys;

/// <summary>
/// API 密钥功能的总装:注册认证方案、授权策略、存储、索引、限流与挂载端点。
/// 总开关只在这里判 —— 关着时除 <c>/api/me/api-keys/settings</c> 外什么都不注册、什么都不挂。
/// </summary>
public static class ApiKeyFeature
{
    /// <summary>注册 API 密钥相关服务。需要已注册 <see cref="MarketDbContext" /> 与 <see cref="TimeProvider" />。</summary>
    public static void AddApiKeys(this IServiceCollection services, ApiKeyOptions options)
    {
        if (!options.Enabled)
        {
            return;
        }
        if (options.MaxLifetimeDays is < 1 or > ApiKeyOptions.HardMaxLifetimeDays)
        {
            throw new InvalidOperationException(
                $"{ApiKeyOptions.SectionName}:MaxLifetimeDays 必须在 1 到 {ApiKeyOptions.HardMaxLifetimeDays} 之间。");
        }
        if (options.DefaultLifetimeDays < 1 || options.DefaultLifetimeDays > options.MaxLifetimeDays)
        {
            throw new InvalidOperationException(
                $"{ApiKeyOptions.SectionName}:DefaultLifetimeDays 必须在 1 到 MaxLifetimeDays({options.MaxLifetimeDays}) 之间。");
        }
        if (options.MaxActiveKeysPerUser < 1)
        {
            throw new InvalidOperationException($"{ApiKeyOptions.SectionName}:MaxActiveKeysPerUser 必须大于 0。");
        }
        if (options.RequestsPerMinute < 1)
        {
            throw new InvalidOperationException($"{ApiKeyOptions.SectionName}:RequestsPerMinute 必须大于 0。");
        }
        if (options.PushesPerHour < 1)
        {
            throw new InvalidOperationException($"{ApiKeyOptions.SectionName}:PushesPerHour 必须大于 0。");
        }

        // 无参 AddAuthentication() 不会改写默认认证方案(仍为统一认证服务的 JwtBearer)。
        services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyDefaults.Scheme, null);
        services.AddAuthorizationBuilder()
                .AddPolicy(MarketPolicies.ApiKey, policy =>
                    policy.AddAuthenticationSchemes(ApiKeyDefaults.Scheme).RequireAuthenticatedUser());

        services.AddSingleton<IApiKeyStore, ApiKeyStore>();
        services.AddHostedService<ApiKeyIndexInitializer>();
        services.AddRateLimiter(limiter =>
        {
            limiter.AddPolicy<(string, string), ApiKeyRateLimit>(ApiKeyRateLimit.PolicyName);
            limiter.AddPolicy<string, ApiKeyPushRateLimit>(ApiKeyPushRateLimit.PolicyName);
        });
    }

    /// <summary>挂载设置端点;功能启用时再装限流中间件并挂载管理与发布端点。必须在鉴权中间件之后调用。</summary>
    public static void MapApiKeys(this WebApplication app, ApiKeyOptions options)
    {
        app.MapApiKeySettingsEndpoint();
        if (!options.Enabled)
        {
            return;
        }
        app.UseRateLimiterOnce();
        app.MapApiKeyManagementEndpoints();
        app.MapPublishEndpoints();
        app.MapKeyUploadEndpoint();
    }
}
