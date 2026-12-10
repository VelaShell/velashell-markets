using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Endpoints;

/// <summary>
/// 需登录的销售端点(审核台与归属人查询):库连不上、超时、写入没能确认落稳时回 503,而不是 500。
///
/// 这时**写没写进去是不知道的**(等多数节点确认时超时的,数据其实已经在主节点上了),所以既不能说成功,也不能说失败,
/// 只能请人刷新后再看。没看清就再做一次也不会坏账:作废、吊销、登记、标已结已经生效过的会被拒,出单会接着补完;
/// 立即生效的比例会多一条一样的历史,不影响账。
///
/// 命令被拒、鉴权没过这类真错误不归这里管,照旧是 500:让人「稍后再试」只会把它藏起来。
/// </summary>
internal sealed class SalesUnavailableFilter(ILogger<SalesUnavailableFilter> logger) : IEndpointFilter
{
    /// <inheritdoc />
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SalesLedgerUnavailableException || SalesLedgerUnavailableException.IsCause(ex))
        {
            HttpContext http = context.HttpContext;
            logger.LogError(ex, "{Subject} 的 {Method} {Path} 没能确认结果:账本暂时不可用。",
                http.User.Subject(), http.Request.Method, http.Request.Path);
            string error = HttpMethods.IsGet(http.Request.Method)
                ? "账本暂时不可用,请稍后再试。"
                : "没能确认结果:可能已经写入,也可能没有。请刷新后再看,没有生效再重做一次。";
            return Results.Json(new { error, code = SalesReportCode.LedgerBusy }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
