using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Endpoints;

/// <summary>出结算单的请求。</summary>
/// <param name="Period">账期 <c>yyyy-MM</c>,必须已经过完。</param>
public sealed record IssueStatementsRequest(string? Period);

/// <summary>标记已结的请求。</summary>
/// <param name="PaymentRef">开发者付款的凭证号,必填。</param>
/// <param name="Note">备注,可空。</param>
public sealed record SettleStatementRequest(string? PaymentRef, string? Note);

/// <summary>审核员管理结算单:出单、查、标记已结。</summary>
public static class SalesStatementEndpoints
{
    private const int MaxPageSize = 100;

    /// <summary>挂载端点(仅在功能启用时调用)。</summary>
    public static void MapSalesStatementEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/moderation/sales/statements")
                                     .RequireAuthorization(MarketPolicies.Moderator)
                                     .AddEndpointFilter<SalesUnavailableFilter>()
                                     .WithTags("Sales");

        group.MapPost("/", IssueAsync).WithSummary("给一个已过完的账期出结算单。可重入:中途断掉就原样再发一次。");
        group.MapGet("/", ListAsync).WithSummary("结算单列表,可按账期、状态筛。");
        group.MapPost("/{id}/settle", SettleAsync).WithSummary("标记一张结算单已收到款。不可撤销。");
    }

    private static async Task<IResult> IssueAsync(
        [FromBody] IssueStatementsRequest request,
        ClaimsPrincipal user,
        StatementService service,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!SalesPeriod.TryParse(request.Period, out SalesPeriod? period))
        {
            return Failure(StatusCodes.Status400BadRequest, "bad_request", "账期的写法是 yyyy-MM。");
        }
        StatementIssueResult result = await service.IssueAsync(period, user.Subject(), time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        if (result.NotBefore is { } notBefore)
        {
            return Results.Json(
                new { error = "这个账期还没过完,现在不能出单。", code = "period_not_closed", notBefore },
                statusCode: StatusCodes.Status409Conflict);
        }
        return Results.Ok(new
        {
            period = result.Period.ToString(),
            completed = result.Completed,
            failures = result.Failures,
            statements = result.Statements.Select(Describe)
        });
    }

    private static async Task<IResult> ListAsync(
        ISalesStatementStore store,
        CancellationToken cancellationToken,
        string? period = null,
        string? status = null,
        int page = 1,
        int size = 20)
    {
        // 前端的「全部」常常是空串。
        period = string.IsNullOrEmpty(period) ? null : period;
        status = string.IsNullOrEmpty(status) ? null : status;
        if (period is not null && !SalesPeriod.TryParse(period, out _))
        {
            return Failure(StatusCodes.Status400BadRequest, "bad_request", "账期的写法是 yyyy-MM。");
        }
        if (status is not (null or SalesStatementStatus.Building or SalesStatementStatus.Issued or SalesStatementStatus.Settled))
        {
            return Failure(StatusCodes.Status400BadRequest, "bad_request", "没有这种状态。");
        }
        size = Math.Clamp(size, 1, MaxPageSize);
        // 上限只为不让跳过的条数溢出,正常翻不到那里。
        page = Math.Clamp(page, 1, int.MaxValue / MaxPageSize);
        (long total, IReadOnlyList<SalesStatement> items) =
            await store.ListAsync(period, status, page, size, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new { total, page, size, items = items.Select(Describe) });
    }

    private static async Task<IResult> SettleAsync(
        string id,
        [FromBody] SettleStatementRequest request,
        ClaimsPrincipal user,
        StatementService service,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        string paymentRef = request.PaymentRef?.Trim() ?? "";
        string? note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        // 凭证号要进日志,不许夹带换行。
        if (paymentRef.Length is 0 or > StatementService.MaxPaymentRefLength || paymentRef.Any(char.IsControl))
        {
            return Failure(StatusCodes.Status400BadRequest, "bad_request",
                $"必须填写付款凭证号,不超过 {StatementService.MaxPaymentRefLength} 字。");
        }
        if (note?.Length > StatementService.MaxNoteLength)
        {
            return Failure(StatusCodes.Status400BadRequest, "bad_request", $"备注不能超过 {StatementService.MaxNoteLength} 字。");
        }
        StatementSettleResult result =
            await service.SettleAsync(id, paymentRef, note, user.Subject(), time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return result.Outcome switch
        {
            StatementSettleOutcome.Settled => Results.Ok(Describe(result.Statement!)),
            StatementSettleOutcome.NotFound => Failure(StatusCodes.Status404NotFound, "statement_not_found", "没有这张结算单。"),
            StatementSettleOutcome.NotIssued => Failure(StatusCodes.Status409Conflict, "statement_not_issued",
                "这张结算单还没出完,请先重新出单补完它。"),
            StatementSettleOutcome.AlreadySettled => Failure(StatusCodes.Status409Conflict, "statement_already_settled",
                "这张结算单已经标记过已结。"),
            StatementSettleOutcome.TotalsMismatch => Failure(StatusCodes.Status409Conflict, "statement_totals_mismatch",
                "这张结算单的合计与账行对不上,请先查库,先别收。"),
            _ => throw new InvalidOperationException($"没有处理的结果 {result.Outcome}。")
        };
    }

    private static IResult Failure(int statusCode, string code, string error) =>
        Results.Json(new { error, code }, statusCode: statusCode);

    private static object Describe(SalesStatement s) => new
    {
        s.Id,
        s.PluginId,
        s.Period,
        s.Currency,
        s.PeriodEnd,
        s.Status,
        s.OwnerSubject,
        s.OwnerName,
        s.SaleCount,
        s.RefundCount,
        s.GrossMinor,
        s.RefundedMinor,
        s.CommissionMinor,
        s.CreatedAt,
        s.CreatedBySubject,
        s.IssuedAt,
        s.IssuedBySubject,
        s.SettledAt,
        s.SettledBySubject,
        s.PaymentRef,
        s.SettleNote
    };
}
