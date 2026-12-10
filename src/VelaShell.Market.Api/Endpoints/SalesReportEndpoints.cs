using Microsoft.AspNetCore.Mvc;
using VelaShell.Market.Api.Services.Sales;

namespace VelaShell.Market.Api.Endpoints;

/// <summary>销售事件的上报入口:给开发者自己的收款服务器用,靠请求签名而不是登录令牌认人。</summary>
public static class SalesReportEndpoints
{
    /// <summary>路由参数名:插件 id。限流按它分区。</summary>
    public const string PluginIdParameter = "pluginId";

    /// <summary>
    /// 路径里插件 id 的长度上限,超出直接 404、不进限流。限流给每个没见过的 id 建一个计数器,
    /// 不限长的话,匿名者拿超长的 id 就能撑大内存。
    /// </summary>
    public const int MaxPluginIdLength = 128;

    /// <summary>请求体上限。一条上报不到 1 KiB;全局那个 512MB 的上限是给上传插件包用的。</summary>
    public const int MaxBodyBytes = 16 * 1024;

    /// <summary>挂载端点(仅在功能启用时调用)。</summary>
    public static void MapSalesReportEndpoints(this IEndpointRouteBuilder app) =>
        app.MapPost($"/api/plugins/{{{PluginIdParameter}:maxlength({MaxPluginIdLength})}}/sales/events", ReportAsync)
           .AllowAnonymous().WithTags("Sales")
           .RequireRateLimiting(SalesReportRateLimit.PolicyName)
           // 准确的线由 ReadBodyAsync 守;这里只是让服务器及早停收。留一倍余量,
           // 因为服务器把分块传输的框架字节也算在内,卡得一样紧会误伤没超长的请求。
           .WithMetadata(new RequestSizeLimitAttribute(2 * MaxBodyBytes))
           .WithSummary("上报一次销售或退款。匿名端点,靠请求签名认人。");

    private static async Task<IResult> ReportAsync(
        string pluginId,
        HttpRequest request,
        SalesReportService service,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        (byte[]? body, SalesReportResult? failure) = await ReadBodyAsync(request, cancellationToken).ConfigureAwait(false);
        // 收完请求体再取时刻:它就是入账时刻,不该包含对方慢慢发送的那段时间。
        DateTimeOffset now = time.GetUtcNow();
        if (body is null)
        {
            return ToHttpResult(failure!, now);
        }
        ReportCredentials.TryRead(request.Headers, out ReportCredentials? credentials);
        SalesReportResult result = await service.HandleAsync(pluginId, credentials, body, now, cancellationToken).ConfigureAwait(false);
        return ToHttpResult(result, now);
    }

    /// <summary>处理结果转成应答。失败时也带上商店时钟,供对方比对时间。</summary>
    internal static IResult ToHttpResult(SalesReportResult result, DateTimeOffset now)
    {
        DateTime serverTime = now.UtcDateTime;
        return result.Receipt is { } receipt
            ? Results.Json(new
            {
                status = result.Code,
                lineKey = receipt.LineKey,
                rateBps = receipt.RateBps,
                commissionMinor = receipt.CommissionMinor,
                postedAt = receipt.PostedAt,
                serverTime
            }, statusCode: result.StatusCode)
            : Results.Json(new
            {
                error = result.Error,
                code = result.Code,
                retryable = result.Retryable,
                serverTime
            }, statusCode: result.StatusCode);
    }

    // 验签要的是收到的原始字节,所以不走模型绑定,自己限长读。
    private static async Task<(byte[]? Body, SalesReportResult? Failure)> ReadBodyAsync(
        HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaxBodyBytes)
        {
            return (null, TooLarge());
        }
        // 多留一个字节:读满了它就说明超长。没带 Content-Length 的请求只能这样发现。
        byte[] buffer = new byte[MaxBodyBytes + 1];
        int length;
        try
        {
            length = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
                                  .ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, TooLarge());
        }
        catch (BadHttpRequestException)
        {
            // 传到一半断了、太慢。服务器原本会回 400,而契约里 400 是「放弃」—— 那会把一条只是网络不好的上报丢掉。
            return (null, SalesReportResult.Fail(SalesReportCode.BodyIncomplete, "请求体没有收全,请重试。"));
        }
        return length > MaxBodyBytes ? (null, TooLarge()) : (buffer[..length], null);
    }

    private static SalesReportResult TooLarge() =>
        SalesReportResult.Fail(SalesReportCode.BodyTooLarge, $"请求体不能超过 {MaxBodyBytes / 1024} KiB。");
}
