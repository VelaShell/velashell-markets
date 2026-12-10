using Microsoft.Extensions.Options;
using MongoDB.Driver;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Services.Sales;

/// <summary>
/// 接收一次销售上报:认人(公钥、插件、时间窗、签名)→ 解析 → 入账。与 HTTP 无关,端点只负责转成应答。
/// </summary>
public sealed class SalesReportService(
    ISalesLedgerStore store,
    IOptions<SalesOptions> options,
    ILogger<SalesReportService> logger)
{
    /// <summary>退款撞上别的并发退款时,最多重读重判几轮。</summary>
    public const int MaxRefundRounds = 3;

    /// <summary>处理一次上报。</summary>
    /// <param name="pluginId">路径里的插件 id。</param>
    /// <param name="credentials">三个签名头;缺失或写法不对时为 null。</param>
    /// <param name="body">原始请求体字节,验签与解析用的是同一份。</param>
    /// <param name="now">市场时钟。比例与账期都按它算。</param>
    /// <param name="cancellationToken">取消。</param>
    public async Task<SalesReportResult> HandleAsync(
        string pluginId,
        ReportCredentials? credentials,
        ReadOnlyMemory<byte> body,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            return await HandleCoreAsync(pluginId, credentials, body, now, cancellationToken).ConfigureAwait(false);
        }
        // 库那头出的错,不管等一等会不会好,对上报方都是「留着重试」。
        catch (Exception ex) when (ex is SalesLedgerUnavailableException or MongoException)
        {
            // 可能已经写进去了、只是没确认落稳。不能当成功(会丢账),也不能让对方放弃;重试时自会认出是重复。
            logger.LogError(ex, "Sales ledger is unavailable (key {KeyId}); the reporter was told to retry.", credentials?.KeyId);
            return SalesReportResult.Fail(SalesReportCode.LedgerBusy, "账本暂时不可用,请稍后重试。");
        }
    }

    private async Task<SalesReportResult> HandleCoreAsync(
        string pluginId,
        ReportCredentials? credentials,
        ReadOnlyMemory<byte> body,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (credentials is null)
        {
            return RejectUntrusted(SalesReportResult.Fail(SalesReportCode.SignatureInvalid, "缺少签名请求头,或写法不对。"), null);
        }
        // 先按指纹取公钥,再核对它是不是这个插件的:一把钥只许替登记它的那个插件记账。
        SalesReporter? reporter = await store.FindReporterAsync(credentials.KeyId, cancellationToken).ConfigureAwait(false);
        if (reporter is null || !string.Equals(reporter.PluginId, pluginId, StringComparison.Ordinal))
        {
            return RejectUntrusted(SalesReportResult.Fail(SalesReportCode.KeyUnknown, "这把公钥没有登记在这个插件名下。"), credentials);
        }
        // 认「可用」而不是排除「已吊销」:以后多出别的状态,默认也是不放行。
        if (!string.Equals(reporter.Status, SalesReporterStatus.Active, StringComparison.Ordinal))
        {
            return RejectUntrusted(SalesReportResult.Fail(SalesReportCode.KeyRevoked, "这把公钥已吊销。"), credentials);
        }
        if (!ReportSignature.IsWithinWindow(credentials.Timestamp, now, options.Value.ClockSkewSeconds))
        {
            return RejectUntrusted(SalesReportResult.Fail(SalesReportCode.TimestampOutOfWindow,
                "签名时间与商店时钟相差太多,请校准时钟(对照应答里的 serverTime)。"), credentials);
        }
        if (!ReporterKey.TryFromSpki(reporter.PublicKeySpki, out ReporterKey? key)
            || !ReportSignature.Verify(key, pluginId, credentials, body.Span))
        {
            return RejectUntrusted(SalesReportResult.Fail(SalesReportCode.SignatureInvalid, "签名不对。"), credentials);
        }

        // 到这里才算认清了是谁。插件在不在要先于内容判:插件不在是市场这边的问题,上报方应当留着重试,
        // 先判内容的话会让它把一条本可以入账的上报丢掉。
        if (!await store.PluginExistsAsync(pluginId, cancellationToken).ConfigureAwait(false))
        {
            return Log(SalesReportResult.Fail(SalesReportCode.PluginNotFound, "没有这个插件。"), pluginId, credentials.KeyId, null);
        }
        if (!SalesEvent.TryParse(body.Span, out SalesEvent? salesEvent, out string? error))
        {
            return Log(SalesReportResult.Fail(SalesReportCode.BadRequest, error), pluginId, credentials.KeyId, null);
        }

        DateTime postedAt = TruncateToMilliseconds(now.UtcDateTime);
        SalesReportResult result = salesEvent.RefundRef is { } refundRef
            ? await RefundAsync(pluginId, credentials.KeyId, salesEvent, refundRef, postedAt, cancellationToken).ConfigureAwait(false)
            : await SaleAsync(pluginId, credentials.KeyId, salesEvent, postedAt, cancellationToken).ConfigureAwait(false);
        return Log(result, pluginId, credentials.KeyId, salesEvent);
    }

    private async Task<SalesReportResult> SaleAsync(
        string pluginId, string keyId, SalesEvent salesEvent, DateTime postedAt, CancellationToken cancellationToken)
    {
        IReadOnlyList<SalesRate> rates = await store.GetRatesAsync(pluginId, cancellationToken).ConfigureAwait(false);
        if (RateSchedule.Resolve(rates.Select(r => new RatePoint(r.EffectiveFrom, r.RateBps)), postedAt) is not { } rateBps)
        {
            // 登记公钥之前必须先有生效的比例(见 SalesAdminService),所以正常走不到这里。走到了就停收:
            // 比例是入账那一刻定死的,按 0 记下去就再也改不回来;让对方重试,比例补上之后自己就通了。
            logger.LogError("Plugin {PluginId} has an active reporter key but no effective rate; the sale was not booked and the reporter was told to retry.", pluginId);
            return SalesReportResult.Fail(SalesReportCode.LedgerBusy, "这个插件还没有生效的分成比例,暂时不能入账,请稍后重试。");
        }
        SaleVerdict fresh = SaleDecision.DecideSale(null, salesEvent.AmountMinor, salesEvent.Currency, rateBps);
        SalesLine line = new()
        {
            Key = SalesLine.SaleKey,
            Kind = SalesLineKind.Sale,
            AmountMinor = fresh.AmountMinor,
            CommissionMinor = fresh.CommissionMinor,
            OccurredAt = salesEvent.OccurredAt,
            PostedAt = postedAt,
            KeyId = keyId,
            EventId = salesEvent.EventId
        };
        SalesOrder order = new()
        {
            Id = SalesOrder.MakeId(pluginId, salesEvent.OrderRef),
            PluginId = pluginId,
            OrderRef = salesEvent.OrderRef,
            Currency = salesEvent.Currency,
            GrossMinor = fresh.AmountMinor,
            RateBps = rateBps,
            CommissionMinor = fresh.CommissionMinor,
            Sku = salesEvent.Sku,
            CreatedAt = postedAt,
            Lines = [line]
        };
        if (await store.RecordSaleAsync(order, cancellationToken).ConfigureAwait(false))
        {
            return SalesReportResult.Success(SalesReportCode.Recorded, Receipt(order, line));
        }

        // 这个订单号已经有了:看它与这一次是不是同一回事。
        SalesOrder? existing = await store.FindOrderAsync(order.Id, cancellationToken).ConfigureAwait(false);
        if (existing is null || FindLine(existing, SalesLine.SaleKey) is not { } booked)
        {
            return SalesReportResult.Fail(SalesReportCode.LedgerBusy, "暂时没能记账,请稍后重试。");
        }
        SaleVerdict verdict = SaleDecision.DecideSale(StateOf(existing), salesEvent.AmountMinor, salesEvent.Currency, rateBps);
        return verdict.Outcome == SaleOutcome.Duplicate
            ? await DuplicateAsync(existing, booked, cancellationToken).ConfigureAwait(false)
            : Refuse(verdict.Outcome);
    }

    private async Task<SalesReportResult> RefundAsync(
        string pluginId, string keyId, SalesEvent salesEvent, string refundRef, DateTime postedAt, CancellationToken cancellationToken)
    {
        string orderId = SalesOrder.MakeId(pluginId, salesEvent.OrderRef);
        string lineKey = SalesLine.RefundKey(refundRef);
        for (int round = 0; round < MaxRefundRounds; round++)
        {
            SalesOrder? order = await store.FindOrderAsync(orderId, cancellationToken).ConfigureAwait(false);
            SalesLine? booked = order is null ? null : FindLine(order, lineKey);
            SaleVerdict verdict = SaleDecision.DecideRefund(
                order is null ? null : StateOf(order), -booked?.AmountMinor, salesEvent.AmountMinor, salesEvent.Currency);
            if (verdict.Outcome == SaleOutcome.Duplicate)
            {
                return await DuplicateAsync(order!, booked!, cancellationToken).ConfigureAwait(false);
            }
            if (verdict.Outcome != SaleOutcome.Record)
            {
                return Refuse(verdict.Outcome);
            }
            SalesLine line = new()
            {
                Key = lineKey,
                Kind = SalesLineKind.Refund,
                AmountMinor = verdict.AmountMinor,
                CommissionMinor = verdict.CommissionMinor,
                OccurredAt = salesEvent.OccurredAt,
                PostedAt = postedAt,
                KeyId = keyId,
                EventId = salesEvent.EventId
            };
            if (await store.RecordRefundAsync(orderId, order!.RefundedMinor, line, cancellationToken).ConfigureAwait(false))
            {
                return SalesReportResult.Success(SalesReportCode.Recorded, Receipt(order, line));
            }
            // 读与写之间订单变了(别的退款先进来、被作废,或同一条重复上报抢先),按新的现状重判。
        }
        return SalesReportResult.Fail(SalesReportCode.LedgerBusy, "这张订单正在被频繁改动,请稍后重试。");
    }

    private async Task<SalesReportResult> DuplicateAsync(SalesOrder order, SalesLine booked, CancellationToken cancellationToken)
    {
        await store.ConfirmAsync(order.Id, cancellationToken).ConfigureAwait(false);
        return SalesReportResult.Success(SalesReportCode.Duplicate, Receipt(order, booked));
    }

    private static SaleState StateOf(SalesOrder order) =>
        new(order.Currency, order.GrossMinor, order.RateBps, order.RefundedMinor, order.VoidedAt is not null);

    private static SalesLine? FindLine(SalesOrder order, string key) => order.Lines.Find(l => l.Key == key);

    private static SalesReceipt Receipt(SalesOrder order, SalesLine line) =>
        new(line.Key, order.RateBps, line.CommissionMinor, line.PostedAt);

    private static SalesReportResult Refuse(SaleOutcome outcome) =>
        outcome switch
        {
            SaleOutcome.AmountConflict => SalesReportResult.Fail(SalesReportCode.AmountConflict,
                "这个编号已经按别的金额或币种入账,不能改写。金额变了请先退款,再用新的订单号上报。"),
            SaleOutcome.OrderVoided => SalesReportResult.Fail(SalesReportCode.OrderVoided, "这张订单已作废。"),
            SaleOutcome.SaleNotFound => SalesReportResult.Fail(SalesReportCode.SaleNotFound,
                "还没有收到这张订单的销售上报,请在它成功之后重试。"),
            SaleOutcome.CurrencyMismatch => SalesReportResult.Fail(SalesReportCode.CurrencyMismatch, "退款的币种与订单不同。"),
            SaleOutcome.RefundExceedsSale => SalesReportResult.Fail(SalesReportCode.RefundExceedsSale, "累计退款会超过订单全额。"),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
        };

    // Mongo 的时间只到毫秒。先截掉,第一次的应答与之后「重复」时读回来的才是同一个值。
    private static DateTime TruncateToMilliseconds(DateTime value) => new(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond, value.Kind);

    // ---- 日志。签名与请求体原文一律不落 ----

    // 还没认清是谁:路径里的插件 id 是对方随手写的,不进日志;公钥指纹已核过写法,可以。
    private SalesReportResult RejectUntrusted(SalesReportResult result, ReportCredentials? credentials)
    {
        logger.LogInformation("Sales report refused: {Code} (key {KeyId}).", result.Code, credentials?.KeyId);
        return result;
    }

    private SalesReportResult Log(SalesReportResult result, string pluginId, string keyId, SalesEvent? salesEvent)
    {
        LogLevel level = result.Receipt is null ? LogLevel.Warning : LogLevel.Information;
        logger.Log(level, "Sales report {Code}: plugin {PluginId}, order {OrderRef}, refund {RefundRef}, event {EventId}, key {KeyId}.",
            result.Code, pluginId, salesEvent?.OrderRef, salesEvent?.RefundRef, salesEvent?.EventId, keyId);
        return result;
    }
}

/// <summary>入账回执。重复上报时,这里是**首次入账**的值。</summary>
/// <param name="LineKey">账行的键。</param>
/// <param name="RateBps">订单的分成比例(万分之一)。</param>
/// <param name="CommissionMinor">这一行的佣金,最小货币单位;退款行是负数。</param>
/// <param name="PostedAt">入账时间(市场时钟,UTC)。</param>
public sealed record SalesReceipt(string LineKey, int RateBps, long CommissionMinor, DateTime PostedAt);

/// <summary>一次上报的处理结果。</summary>
/// <param name="StatusCode">HTTP 状态码,见 <see cref="SalesReportCode.StatusOf" />。</param>
/// <param name="Code">结果代码,取值见 <see cref="SalesReportCode" />。</param>
/// <param name="Error">失败时给人看的原因。</param>
/// <param name="Receipt">成功时的回执;失败为 null。</param>
public sealed record SalesReportResult(int StatusCode, string Code, string? Error, SalesReceipt? Receipt)
{
    /// <summary>
    /// 上报方该不该重试。契约规定它只看状态码:400 / 409 / 413 / 422 放弃,其余一律重试;这里只是把同一条规则写明。
    /// </summary>
    public bool Retryable =>
        Receipt is null
        && StatusCode is not (StatusCodes.Status400BadRequest or StatusCodes.Status409Conflict
            or StatusCodes.Status413PayloadTooLarge or StatusCodes.Status422UnprocessableEntity);

    /// <summary>成功。</summary>
    public static SalesReportResult Success(string code, SalesReceipt receipt) =>
        new(SalesReportCode.StatusOf(code), code, null, receipt);

    /// <summary>失败。</summary>
    public static SalesReportResult Fail(string code, string error) => new(SalesReportCode.StatusOf(code), code, error, null);
}

/// <summary>上报的结果代码。它们是契约的一部分,改不得。</summary>
public static class SalesReportCode
{
    /// <summary>已入账。</summary>
    public const string Recorded = "recorded";

    /// <summary>之前已经入过账,这次没有再记。</summary>
    public const string Duplicate = "duplicate";

    /// <summary>请求体不合契约。</summary>
    public const string BadRequest = "bad_request";

    /// <summary>请求体太大。</summary>
    public const string BodyTooLarge = "body_too_large";

    /// <summary>请求体没收全。</summary>
    public const string BodyIncomplete = "body_incomplete";

    /// <summary>公钥没有登记在这个插件名下。</summary>
    public const string KeyUnknown = "key_unknown";

    /// <summary>公钥已吊销。</summary>
    public const string KeyRevoked = "key_revoked";

    /// <summary>签名不对,或签名请求头缺失、写法不对。</summary>
    public const string SignatureInvalid = "signature_invalid";

    /// <summary>签名时间偏差太大。</summary>
    public const string TimestampOutOfWindow = "timestamp_out_of_window";

    /// <summary>没有这个插件。</summary>
    public const string PluginNotFound = "plugin_not_found";

    /// <summary>同一个编号已经按别的金额或币种入账。</summary>
    public const string AmountConflict = "amount_conflict";

    /// <summary>订单已作废。</summary>
    public const string OrderVoided = "order_voided";

    /// <summary>累计退款会超过订单全额。</summary>
    public const string RefundExceedsSale = "refund_exceeds_sale";

    /// <summary>退款的币种与订单不同。</summary>
    public const string CurrencyMismatch = "currency_mismatch";

    /// <summary>退款对应的销售还没有上报。</summary>
    public const string SaleNotFound = "sale_not_found";

    /// <summary>上报太频繁。</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>并发太多、账本暂时不可用,或插件还没有生效的比例,这次没能确认记上。</summary>
    public const string LedgerBusy = "ledger_busy";

    /// <summary>代码对应的 HTTP 状态码。上报方只看状态码,所以这张表就是「放弃还是重试」的全部依据。</summary>
    public static int StatusOf(string code) =>
        code switch
        {
            Recorded or Duplicate => StatusCodes.Status200OK,
            BadRequest => StatusCodes.Status400BadRequest,
            KeyUnknown or KeyRevoked or SignatureInvalid or TimestampOutOfWindow => StatusCodes.Status401Unauthorized,
            PluginNotFound => StatusCodes.Status404NotFound,
            BodyIncomplete => StatusCodes.Status408RequestTimeout,
            AmountConflict or OrderVoided => StatusCodes.Status409Conflict,
            BodyTooLarge => StatusCodes.Status413PayloadTooLarge,
            RefundExceedsSale or CurrencyMismatch => StatusCodes.Status422UnprocessableEntity,
            SaleNotFound => StatusCodes.Status424FailedDependency,
            RateLimited => StatusCodes.Status429TooManyRequests,
            LedgerBusy => StatusCodes.Status503ServiceUnavailable,
            _ => throw new ArgumentOutOfRangeException(nameof(code), code, null)
        };
}
