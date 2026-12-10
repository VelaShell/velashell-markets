using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Endpoints;

/// <summary>登记上报公钥的请求。</summary>
/// <param name="Label">给人看的名字。</param>
/// <param name="PublicKeyPem">公钥,PEM。</param>
public sealed record SalesReporterRequest(string? Label, string? PublicKeyPem);

/// <summary>设分成比例的请求。</summary>
/// <param name="RateBps">比例(万分之一),0–10000。</param>
/// <param name="EffectiveFrom">生效时间,**unix 秒**;不给就是立即。给了必须晚于现在,最多一年后。</param>
/// <param name="Note">备注,可空。</param>
public sealed record SalesRateRequest(int? RateBps, long? EffectiveFrom, string? Note);

/// <summary>作废订单的请求。</summary>
/// <param name="OrderRef">上报方的订单号。放请求体而不放路径:订单号允许写成 <c>..</c>,放路径里会被规范化掉。</param>
/// <param name="Reason">原因,必填。</param>
public sealed record SalesVoidRequest(string? OrderRef, string? Reason);

/// <summary>审核员管理销售分成:上报公钥、分成比例、作废订单、出结算单。</summary>
public static class SalesModerationEndpoints
{
    /// <summary>挂载端点(仅在功能启用时调用)。</summary>
    public static void MapSalesModerationEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/moderation/sales/plugins")
                                     .RequireAuthorization(MarketPolicies.Moderator)
                                     .AddEndpointFilter<SalesUnavailableFilter>()
                                     .WithTags("Sales");

        group.MapGet("/", PluginsAsync).WithSummary("登记过公钥或设过比例的插件一览。");
        group.MapGet("/{pluginId}/reporters", ReportersAsync).WithSummary("一个插件的上报公钥(含已吊销)。");
        group.MapPost("/{pluginId}/reporters", AddReporterAsync).WithSummary("登记一把上报公钥(PEM)。");
        group.MapPost("/{pluginId}/reporters/{keyId}/revoke", RevokeReporterAsync).WithSummary("吊销一把上报公钥,不可恢复。");
        group.MapGet("/{pluginId}/rates", RatesAsync).WithSummary("一个插件的分成比例历史。");
        group.MapPost("/{pluginId}/rates", AddRateAsync).WithSummary("新增一条分成比例,不许追溯。");
        group.MapPost("/{pluginId}/orders/void", VoidOrderAsync).WithSummary("作废一张还没进结算单的订单,不可恢复。");
    }

    private static async Task<IResult> PluginsAsync(SalesAdminService service, CancellationToken cancellationToken)
    {
        IReadOnlyList<SalesPluginOverview> plugins = await service.ListPluginsAsync(cancellationToken).ConfigureAwait(false);
        return Results.Ok(plugins.Select(p => new
        {
            p.PluginId,
            displayName = p.Plugin?.DisplayName ?? p.PluginId,
            ownerSubject = p.Plugin?.OwnerSubject,
            ownerName = p.Plugin?.OwnerName,
            p.RateBps,
            nextRate = SalesViews.NextRate(p.NextRate),
            p.ActiveReporters,
            p.TotalReporters,
            open = p.Open.Select(SalesViews.Open)
        }));
    }

    private static async Task<IResult> ReportersAsync(
        string pluginId, ISalesQueryStore queries, ISalesLedgerStore ledger, CancellationToken cancellationToken)
    {
        if (!await ledger.PluginExistsAsync(pluginId, cancellationToken).ConfigureAwait(false))
        {
            return NoSuchPlugin();
        }
        IReadOnlyList<SalesReporter> reporters = await queries.GetReportersAsync(pluginId, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new
        {
            maxActive = SalesAdminService.MaxActiveReporters,
            items = reporters.Select(ReporterView)
        });
    }

    private static async Task<IResult> AddReporterAsync(string pluginId, [FromBody] SalesReporterRequest request,
        SalesAdminService service, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        SalesAdminResult<SalesReporter> result = await service.AddReporterAsync(
            pluginId, request.Label, request.PublicKeyPem, user.Subject(), cancellationToken).ConfigureAwait(false);
        return result.Value is { } reporter ? Results.Ok(ReporterView(reporter)) : Failure(result);
    }

    private static async Task<IResult> RevokeReporterAsync(string pluginId, string keyId, [FromBody] ModerationReason reason,
        SalesAdminService service, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        SalesAdminResult<SalesReporter> result = await service.RevokeReporterAsync(
            pluginId, keyId, reason.Reason, user.Subject(), cancellationToken).ConfigureAwait(false);
        return result.Value is null ? Failure(result) : Results.NoContent();
    }

    private static async Task<IResult> RatesAsync(
        string pluginId, ISalesLedgerStore ledger, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!await ledger.PluginExistsAsync(pluginId, cancellationToken).ConfigureAwait(false))
        {
            return NoSuchPlugin();
        }
        IReadOnlyList<SalesRate> rates = await ledger.GetRatesAsync(pluginId, cancellationToken).ConfigureAwait(false);
        DateTime now = time.GetUtcNow().UtcDateTime;
        SalesRate? current = rates.Where(r => r.EffectiveFrom <= now).MaxBy(r => r.EffectiveFrom);
        return Results.Ok(new
        {
            // 一条都没有生效时是 null,与明确设成 0 分得开。
            currentRateBps = RateSchedule.Resolve(rates.Select(r => new RatePoint(r.EffectiveFrom, r.RateBps)), now),
            items = rates.OrderByDescending(r => r.EffectiveFrom).Select(r => new
            {
                r.RateBps,
                r.EffectiveFrom,
                state = r.EffectiveFrom > now ? "upcoming" : ReferenceEquals(r, current) ? "current" : "past",
                r.SetAt,
                r.SetBySubject,
                r.Note
            })
        });
    }

    private static async Task<IResult> AddRateAsync(string pluginId, [FromBody] SalesRateRequest request,
        SalesAdminService service, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        SalesAdminResult<SalesRate> result = await service.AddRateAsync(
            pluginId, request.RateBps, request.EffectiveFrom, request.Note, user.Subject(), cancellationToken).ConfigureAwait(false);
        return result.Value is { } rate
            ? Results.Ok(new { rate.RateBps, rate.EffectiveFrom, rate.SetAt, rate.SetBySubject, rate.Note })
            : Failure(result);
    }

    private static async Task<IResult> VoidOrderAsync(string pluginId, [FromBody] SalesVoidRequest request,
        SalesAdminService service, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        SalesAdminResult<SalesOrder> result = await service.VoidOrderAsync(
            pluginId, request.OrderRef, request.Reason, user.Subject(), cancellationToken).ConfigureAwait(false);
        return result.Value is null ? Failure(result) : Results.NoContent();
    }

    private static object ReporterView(SalesReporter reporter) =>
        new
        {
            keyId = reporter.Id,
            reporter.Label,
            reporter.Status,
            reporter.AddedAt,
            reporter.AddedBySubject,
            reporter.RevokedAt,
            reporter.RevokedBySubject,
            reporter.RevokeReason
        };

    private static IResult NoSuchPlugin() => Results.NotFound(new { error = "没有这个插件。" });

    private static IResult Failure<T>(SalesAdminResult<T> result) where T : class =>
        Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
}
