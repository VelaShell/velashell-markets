using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace VelaShell.Market.Api.Services.Sales;

/// <summary>一次上报的内容(契约 v1)。拿得到实例就说明每个字段都已经过校验,可以直接拿去记账。</summary>
/// <remarks>
/// 出现契约之外的字段就拒收:个人信息大多是「顺手带上」的,收下来再忽略等于替对方存了一份。
/// 编号类字段的字符集里没有 <c>@</c> 与空白,也是为了这个 —— 邮箱、姓名写不进来。
/// </remarks>
public sealed class SalesEvent
{
    /// <summary>编号类字段的最大长度。</summary>
    public const int MaxReferenceLength = 64;

    // 9999-12-31T23:59:59Z。再大 DateTime 装不下;误填成毫秒的也落在这之外。
    private const long MaxUnixSeconds = 253_402_300_799;

    // Strict:不认识的字段、重复的字段、大小写不同的字段名一律报错。
    private static readonly JsonSerializerOptions Strict = new(JsonSerializerOptions.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // 契约只有一层,不必替深层嵌套的垃圾花力气。
        MaxDepth = 4
    };

    private SalesEvent()
    {
    }

    /// <summary>事件号,仅供追踪,不作幂等键。</summary>
    public required string EventId { get; init; }

    /// <summary>上报方的订单号。</summary>
    public required string OrderRef { get; init; }

    /// <summary>退款编号。为空 = 这是一次销售,不为空 = 这是一次退款。</summary>
    public required string? RefundRef { get; init; }

    /// <summary>金额,最小货币单位,恒为正。销售是订单全额,退款是本次退的数。</summary>
    public required long AmountMinor { get; init; }

    /// <summary>币种,三位大写字母。</summary>
    public required string Currency { get; init; }

    /// <summary>上报方所说的发生时间(UTC),仅供展示。</summary>
    public required DateTime OccurredAt { get; init; }

    /// <summary>商品编号,可空。</summary>
    public required string? Sku { get; init; }

    /// <summary>从原始请求体解析并校验。任何坏输入都返回 false,不抛异常。</summary>
    /// <param name="body">原始请求体。</param>
    /// <param name="salesEvent">解析结果。</param>
    /// <param name="error">给人看的原因。不带请求体的原文:它会进应答,也可能进日志。</param>
    public static bool TryParse(
        ReadOnlySpan<byte> body,
        [NotNullWhen(true)] out SalesEvent? salesEvent,
        [NotNullWhen(false)] out string? error)
    {
        salesEvent = null;
        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(body, Strict);
        }
        catch (JsonException)
        {
            error = "请求体不是合法的 JSON,或者带了契约之外的字段、类型不对、字段重复。";
            return false;
        }
        error = payload is null ? "请求体不能是 null。" : Explain(payload);
        if (error is not null)
        {
            return false;
        }
        salesEvent = new()
        {
            EventId = payload!.EventId!,
            OrderRef = payload.OrderRef!,
            RefundRef = payload.RefundRef,
            AmountMinor = payload.AmountMinor!.Value,
            Currency = payload.Currency!,
            OccurredAt = DateTimeOffset.FromUnixTimeSeconds(payload.OccurredAt!.Value).UtcDateTime,
            Sku = payload.Sku
        };
        return true;
    }

    private static string? Explain(Payload payload)
    {
        if (!IsEventId(payload.EventId))
        {
            return $"eventId 必填,最多 {MaxReferenceLength} 个可见的 ASCII 字符,不含空白与 @。";
        }
        switch (payload.Type)
        {
            case "paid" when payload.RefundRef is not null:
                return "type 为 paid 时不能带 refundRef。";
            case "refunded" when !IsReference(payload.RefundRef):
                return $"type 为 refunded 时 refundRef 必填,{ReferenceRule}";
            case "paid" or "refunded":
                break;
            default:
                return "type 必须是 paid 或 refunded。";
        }
        if (!IsReference(payload.OrderRef))
        {
            return $"orderRef 必填,{ReferenceRule}";
        }
        if (payload.AmountMinor is not (> 0 and <= SalesMath.MaxAmountMinor))
        {
            return $"amountMinor 必填,是 1 到 {SalesMath.MaxAmountMinor} 的整数(最小货币单位)。";
        }
        if (payload.Currency is not { Length: 3 } currency || !currency.All(char.IsAsciiLetterUpper))
        {
            return "currency 必填,是三位大写字母的 ISO 4217 代码。";
        }
        if (payload.OccurredAt is not (> 0 and <= MaxUnixSeconds))
        {
            return "occurredAt 必填,是 unix 秒(不是毫秒)。";
        }
        return payload.Sku is null || IsReference(payload.Sku) ? null : $"sku 可以不填;填了就要{ReferenceRule}";
    }

    private static string ReferenceRule => $"1 到 {MaxReferenceLength} 个字符,只能用字母、数字与 . _ -。";

    private static bool IsReference([NotNullWhen(true)] string? value) =>
        value is { Length: > 0 and <= MaxReferenceLength }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    // 比编号宽一些(允许冒号之类的分隔符),但同样不收空白与 @。
    private static bool IsEventId([NotNullWhen(true)] string? value) =>
        value is { Length: > 0 and <= MaxReferenceLength } && value.All(c => c is > ' ' and < '\x7f' and not '@');

    // 请求体的原样。字段全可空:缺了哪个要由 Explain 说清楚,而不是让反序列化器抛一句英文。
    private sealed record Payload
    {
        public string? EventId { get; init; }

        public string? Type { get; init; }

        public string? OrderRef { get; init; }

        public string? RefundRef { get; init; }

        public long? AmountMinor { get; init; }

        public string? Currency { get; init; }

        public long? OccurredAt { get; init; }

        public string? Sku { get; init; }
    }
}
