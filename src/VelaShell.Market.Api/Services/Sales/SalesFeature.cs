using VelaShell.Market.Api.Endpoints;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Services.Sales;

/// <summary>
/// 销售分成的总装:注册服务、挂端点。总开关只在这里判 —— 关着时除设置端点外什么都不注册、什么都不挂。
/// </summary>
public static class SalesFeature
{
    /// <summary>注册服务。需要已经注册了 <see cref="MarketDbContext" /> 与 <see cref="TimeProvider" />。</summary>
    public static void AddSales(this IServiceCollection services, SalesOptions options)
    {
        if (!options.Enabled)
        {
            return;
        }
        // 这两个写错的后果都要等第一条上报进来才看得见(前者每条都 500,后者每条都 401),不如启动就失败。
        if (options.ReportsPerMinute < 1)
        {
            throw new InvalidOperationException($"{SalesOptions.SectionName}:ReportsPerMinute 必须大于 0。");
        }
        if (options.ClockSkewSeconds < 1)
        {
            throw new InvalidOperationException($"{SalesOptions.SectionName}:ClockSkewSeconds 必须大于 0。");
        }
        // 这两个写错则要等到月底出单那一刻才看得见。
        if (options.PeriodUtcOffsetHours is < SalesPeriod.MinUtcOffsetHours or > SalesPeriod.MaxUtcOffsetHours)
        {
            throw new InvalidOperationException(
                $"{SalesOptions.SectionName}:PeriodUtcOffsetHours 必须在 {SalesPeriod.MinUtcOffsetHours} 到 {SalesPeriod.MaxUtcOffsetHours} 之间。");
        }
        if (options.CloseGraceMinutes < SalesOptions.MinCloseGraceMinutes)
        {
            throw new InvalidOperationException(
                $"{SalesOptions.SectionName}:CloseGraceMinutes 不能小于 {SalesOptions.MinCloseGraceMinutes}:账期最后一刻收到的上报要等它写完库,等得太短,出单之后还会冒出本该算进去的账行。");
        }
        services.AddHostedService<SalesIndexInitializer>();
        services.AddSingleton<ISalesLedgerStore, SalesLedgerStore>();
        services.AddSingleton<SalesReportService>();
        services.AddSingleton<ISalesQueryStore, SalesQueryStore>();
        services.AddSingleton<SalesAdminService>();
        services.AddSingleton<ISalesStatementStore, SalesStatementStore>();
        services.AddSingleton<StatementService>();
        services.AddRateLimiter(limiter =>
            limiter.AddPolicy<(string, string, string), SalesReportRateLimit>(SalesReportRateLimit.PolicyName));
    }

    /// <summary>挂端点。要在还原转发头(UseForwardedHeaders)与鉴权中间件之后调用。</summary>
    public static void MapSales(this WebApplication app, SalesOptions options)
    {
        app.MapSalesSettingsEndpoint();
        if (!options.Enabled)
        {
            return;
        }
        // 没有全局限流器:只有标了策略的端点受影响,其余端点一如既往。
        app.UseRateLimiterOnce();
        app.MapSalesReportEndpoints();
        app.MapSalesOwnerEndpoints();
        app.MapSalesModerationEndpoints();
        app.MapSalesStatementEndpoints();
    }
}
