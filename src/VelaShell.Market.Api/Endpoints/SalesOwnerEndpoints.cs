using System.Security.Claims;
using Microsoft.Extensions.Options;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Endpoints;

/// <summary>插件归属人查看自己插件的销售与结算。</summary>
public static class SalesOwnerEndpoints
{
    private const string PluginIdParameter = "pluginId";

    /// <summary>
    /// 挂载设置端点。功能关着时它也在:前端靠它决定显不显示销售相关的入口,
    /// 拿 404 来表示「没启用」的话,就与「接口写错了」分不开了。
    /// </summary>
    public static void MapSalesSettingsEndpoint(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/me/sales/settings", Settings)
           .RequireAuthorization().WithTags("Sales")
           .WithSummary("商店是否启用了销售分成。");

    /// <summary>挂载归属人的查询端点(仅在功能启用时调用)。</summary>
    public static void MapSalesOwnerEndpoints(this IEndpointRouteBuilder app)
    {
        // 归属判断挂在整组上,而不是各端点自己记得做:漏掉一个就把别人的账露出去了。
        // 它自己也要读库,所以断库的应答排在它外面。
        RouteGroupBuilder group = app.MapGroup($"/api/plugins/{{{PluginIdParameter}}}/sales")
                                     .RequireAuthorization()
                                     .AddEndpointFilter<SalesUnavailableFilter>()
                                     .AddEndpointFilter(RequireOwnerOrModeratorAsync)
                                     .WithTags("Sales");

        group.MapGet("/summary", SummaryAsync).WithSummary("销售概览:比例、未结合计、应付平台的佣金。仅归属人或审核员。");
        group.MapGet("/orders", OrdersAsync).WithSummary("订单与账行。仅归属人或审核员。");
        group.MapGet("/statements", StatementsAsync).WithSummary("结算单列表。仅归属人或审核员。");
        group.MapGet("/statements/{statementId}", StatementAsync).WithSummary("一张结算单与它收的账行。仅归属人或审核员。");
    }

    private static IResult Settings(IOptions<SalesOptions> options) => Results.Ok(new { enabled = options.Value.Enabled });

    private static async ValueTask<object?> RequireOwnerOrModeratorAsync(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        HttpContext http = context.HttpContext;
        string pluginId = (string)http.Request.RouteValues[PluginIdParameter]!;
        string? owner = await http.RequestServices.GetRequiredService<ISalesQueryStore>()
                                  .FindOwnerAsync(pluginId, http.RequestAborted).ConfigureAwait(false);
        if (owner is null)
        {
            return Results.NotFound(new { error = "没有这个插件。" });
        }
        string subject = http.User.Subject();
        return string.Equals(owner, subject, StringComparison.Ordinal)
               || http.RequestServices.GetRequiredService<IOptions<MarketAuthOptions>>().Value.ModeratorSubjects.Contains(subject)
            ? await next(context).ConfigureAwait(false)
            : Results.Problem(statusCode: StatusCodes.Status403Forbidden, detail: "只有插件拥有者或审核员能查看销售。");
    }

    private static async Task<IResult> SummaryAsync(string pluginId, ISalesQueryStore queries, ISalesLedgerStore ledger,
        TimeProvider time, CancellationToken cancellationToken)
    {
        IReadOnlyList<SalesRate> rates = await ledger.GetRatesAsync(pluginId, cancellationToken).ConfigureAwait(false);
        List<RatePoint> points = [.. rates.Select(r => new RatePoint(r.EffectiveFrom, r.RateBps))];
        IReadOnlyList<SalesReporter> reporters = await queries.GetReportersAsync(pluginId, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<SalesOpenTotals> open = await queries.GetOpenTotalsAsync([pluginId], cancellationToken).ConfigureAwait(false);
        IReadOnlyList<SalesPayableTotals> payable = await queries.GetPayableTotalsAsync(pluginId, cancellationToken).ConfigureAwait(false);
        DateTime now = time.GetUtcNow().UtcDateTime;
        return Results.Ok(new
        {
            pluginId,
            rateBps = RateSchedule.Resolve(points, now),
            nextRate = SalesViews.NextRate(RateSchedule.Next(points, now)),
            activeKeyIds = reporters.Where(r => r.Status == SalesReporterStatus.Active).Select(r => r.Id),
            open = open.Select(SalesViews.Open),
            payable = payable.Select(p => new { p.Currency, p.StatementCount, p.CommissionMinor })
        });
    }

    private static async Task<IResult> OrdersAsync(string pluginId, ISalesQueryStore queries, CancellationToken cancellationToken,
        bool? open = null, int page = 1, int size = 20)
    {
        SalesPaging paging = SalesPaging.Of(page, size);
        SalesPage<SalesOrder> orders = await queries.ListOrdersAsync(pluginId, open, paging.Skip, paging.Size, cancellationToken)
                                                    .ConfigureAwait(false);
        return Results.Ok(SalesViews.Page(orders, paging, o => new
        {
            o.OrderRef,
            o.Currency,
            o.GrossMinor,
            o.RateBps,
            o.CommissionMinor,
            o.RefundedMinor,
            o.RefundedCommissionMinor,
            o.Sku,
            o.CreatedAt,
            o.VoidedAt,
            o.VoidReason,
            lines = o.Lines.Select(l => new
            {
                l.Key,
                l.Kind,
                l.AmountMinor,
                l.CommissionMinor,
                l.OccurredAt,
                l.PostedAt,
                l.KeyId,
                l.EventId,
                l.StatementId
            })
        }));
    }

    private static async Task<IResult> StatementsAsync(string pluginId, ISalesQueryStore queries, CancellationToken cancellationToken,
        int page = 1, int size = 20)
    {
        SalesPaging paging = SalesPaging.Of(page, size);
        SalesPage<SalesStatement> statements = await queries.ListStatementsAsync(pluginId, paging.Skip, paging.Size, cancellationToken)
                                                            .ConfigureAwait(false);
        return Results.Ok(SalesViews.Page(statements, paging, StatementView));
    }

    private static async Task<IResult> StatementAsync(string pluginId, string statementId, ISalesQueryStore queries,
        CancellationToken cancellationToken, int page = 1, int size = 20)
    {
        SalesStatement? statement = await queries.FindStatementAsync(pluginId, statementId, cancellationToken).ConfigureAwait(false);
        if (statement is null)
        {
            return Results.NotFound(new { error = "没有这张结算单。" });
        }
        SalesPaging paging = SalesPaging.Of(page, size);
        SalesPage<SalesBookedLine> lines = await queries.ListStatementLinesAsync(
            pluginId, statementId, paging.Skip, paging.Size, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new
        {
            statement = StatementView(statement),
            lines = SalesViews.Page(lines, paging, l => new
            {
                l.OrderRef,
                l.Sku,
                l.RateBps,
                l.Line.Key,
                l.Line.Kind,
                l.Line.AmountMinor,
                l.Line.CommissionMinor,
                l.Line.OccurredAt,
                l.Line.PostedAt
            })
        });
    }

    // 谁出的单、谁标的已结、结算备注是商店内部的事,不给归属人看;付款凭证号要给,那是他对账用的。
    private static object StatementView(SalesStatement s) =>
        new
        {
            s.Id,
            s.Period,
            s.Currency,
            s.PeriodEnd,
            s.Status,
            s.SaleCount,
            s.RefundCount,
            s.GrossMinor,
            s.RefundedMinor,
            s.CommissionMinor,
            s.CreatedAt,
            s.IssuedAt,
            s.SettledAt,
            s.PaymentRef
        };
}
