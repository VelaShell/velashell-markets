using System.Globalization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.IdGenerators;

// 销售分成的四个模型。三条通用约定:
//
// 1. 金额一律是 long 的「最小货币单位」(字段后缀 Minor),币种是 ISO 4217 的三位大写代码。
//    不用小数类型:分成要逐笔取整、再逐笔冲回,口径必须是整数。
// 2. 主键由业务键拼成的字符串。重复上报、重复出单都由 _id 冲突挡掉,不靠「先查再写」。
// 3. 每个时间字段都显式写了 Utc。EasilyNET 给 DateTime 注册的全局序列化器读出来是本地时间,
//    而 DateTime 的比较不看 Kind —— 容器设了时区的话,账期边界会整整错开那几个小时,而且不报错。
namespace VelaShell.Market.Domain;

/// <summary>
/// 一张已上报的销售订单。一张订单一个文档:销售与它的全部退款都在同一个文档里,
/// 于是「累计退款不超过原价」这类约束一次单文档原子写就能守住,不需要多文档事务。
/// </summary>
public sealed class SalesOrder
{
    /// <summary>主键 <c>{pluginId}:{orderRef}</c>,见 <see cref="MakeId" />。</summary>
    [BsonId(IdGenerator = typeof(StringObjectIdGenerator))]
    public required string Id { get; set; }

    /// <summary>所属插件 id。</summary>
    public required string PluginId { get; set; }

    /// <summary>上报方的订单号(不透明编号,不含个人信息)。</summary>
    public required string OrderRef { get; set; }

    /// <summary>币种,ISO 4217 三位大写。</summary>
    public required string Currency { get; set; }

    /// <summary>订单全额,最小货币单位,恒大于 0。</summary>
    public long GrossMinor { get; set; }

    /// <summary>分成比例(万分之一),入账那一刻的快照。之后改比例不影响这张订单及其退款。</summary>
    public int RateBps { get; set; }

    /// <summary>销售佣金,最小货币单位。</summary>
    public long CommissionMinor { get; set; }

    /// <summary>累计已退金额,恒不小于 0、不大于 <see cref="GrossMinor" />。</summary>
    public long RefundedMinor { get; set; }

    /// <summary>累计已冲回的佣金,恒不小于 0、不大于 <see cref="CommissionMinor" />。</summary>
    public long RefundedCommissionMinor { get; set; }

    /// <summary>上报方的商品编号(可空,仅供对账)。</summary>
    public string? Sku { get; set; }

    /// <summary>订单入账时间(市场时钟,UTC)。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime CreatedAt { get; set; }

    /// <summary>作废时间(UTC)。非空 = 已作废,不进任何结算单。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime? VoidedAt { get; set; }

    /// <summary>执行作废的审核员身份主体。</summary>
    public string? VoidedBySubject { get; set; }

    /// <summary>作废原因。</summary>
    public string? VoidReason { get; set; }

    /// <summary>账行:一条销售,后面跟零到多条退款。**只增不改**。</summary>
    public List<SalesLine> Lines { get; set; } = [];

    /// <summary>拼主键。插件 id 里没有冒号,所以不会有两组业务键拼出同一个主键。</summary>
    public static string MakeId(string pluginId, string orderRef) => $"{pluginId}:{orderRef}";
}

/// <summary>
/// 一条账行。写进去之后金额永不再改;唯一会被后补的是 <see cref="StatementId" />,而且只补一次。
/// 改错只能靠再加一条(退款冲红)。
/// </summary>
public sealed class SalesLine
{
    /// <summary>销售行的键。</summary>
    public const string SaleKey = "sale";

    /// <summary>行键,同一张订单内唯一:<see cref="SaleKey" /> 或 <see cref="RefundKey" />。</summary>
    public required string Key { get; set; }

    /// <summary>行的种类,取值见 <see cref="SalesLineKind" />。</summary>
    public required string Kind { get; set; }

    /// <summary>金额,最小货币单位。销售为正,退款为负。</summary>
    public long AmountMinor { get; set; }

    /// <summary>佣金,最小货币单位,与 <see cref="AmountMinor" /> 同号(比例很小时可能是 0)。</summary>
    public long CommissionMinor { get; set; }

    /// <summary>上报方所说的发生时间(UTC)。**仅供展示**,不参与任何记账判断。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime OccurredAt { get; set; }

    /// <summary>入账时间(市场时钟,UTC)。比例与账期都按它算。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime PostedAt { get; set; }

    /// <summary>上报时所用公钥的 kid。私钥泄露时据此找出可疑的行。</summary>
    public required string KeyId { get; set; }

    /// <summary>上报方的事件号,仅供追踪,不作幂等键。</summary>
    public required string EventId { get; set; }

    /// <summary>所属结算单的主键。为空 = 还没进任何结算单。</summary>
    public string? StatementId { get; set; }

    /// <summary>退款行的键。</summary>
    public static string RefundKey(string refundRef) => $"refund:{refundRef}";
}

/// <summary>
/// 账行的种类。刻意用字符串而不是枚举:以后加种类(例如人工调整)不必改已有的库。
/// </summary>
public static class SalesLineKind
{
    /// <summary>销售。</summary>
    public const string Sale = "sale";

    /// <summary>退款。</summary>
    public const string Refund = "refund";
}

/// <summary>
/// 一条分成比例。**只增不改不删** —— 这个集合本身就是比例的变更历史,
/// 某一刻该用哪个比例 = 生效时间不晚于那一刻的最新一条。
/// </summary>
public sealed class SalesRate
{
    /// <summary>主键 <c>{pluginId}:{生效时间的 unix 秒}</c>,见 <see cref="MakeId(string, long)" />。</summary>
    [BsonId(IdGenerator = typeof(StringObjectIdGenerator))]
    public required string Id { get; set; }

    /// <summary>所属插件 id。</summary>
    public required string PluginId { get; set; }

    /// <summary>分成比例(万分之一),0–10000。</summary>
    public int RateBps { get; set; }

    /// <summary>生效时间(市场时钟,UTC)。不许早于设置那一刻,即不许追溯。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime EffectiveFrom { get; set; }

    /// <summary>设置时间(UTC)。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime SetAt { get; set; }

    /// <summary>设置人的身份主体。</summary>
    public required string SetBySubject { get; set; }

    /// <summary>备注。</summary>
    public string? Note { get; set; }

    /// <summary>拼主键:同一插件同一秒只能有一条,重复设置撞 <c>_id</c>。</summary>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="effectiveFrom">生效时间,unix 秒。</param>
    public static string MakeId(string pluginId, long effectiveFrom) =>
        $"{pluginId}:{effectiveFrom.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// 同上,收一个时刻。没写明时区的(<see cref="DateTimeKind.Unspecified" />)直接抛:
    /// 当成机器本地时间的话,比例会按服务器所在的时区静默错开几个小时。
    /// </summary>
    public static string MakeId(string pluginId, DateTime effectiveFrom) =>
        effectiveFrom.Kind == DateTimeKind.Unspecified
            ? throw new ArgumentException("生效时间必须写明时区。", nameof(effectiveFrom))
            : MakeId(pluginId, new DateTimeOffset(effectiveFrom).ToUnixTimeSeconds());
}

/// <summary>
/// 上报公钥。市场只存公钥,私钥始终在上报方手里;一个插件可以同时有几把,留出换钥的重叠期。
/// </summary>
public sealed class SalesReporter
{
    /// <summary>
    /// 主键 = kid = 公钥 SPKI(DER)的 SHA-256 前 16 位小写十六进制。
    /// 由公钥本身算出,上报方自己也能算;同一把公钥因此不可能登记给两个插件。
    /// </summary>
    [BsonId(IdGenerator = typeof(StringObjectIdGenerator))]
    public required string Id { get; set; }

    /// <summary>所属插件 id。</summary>
    public required string PluginId { get; set; }

    /// <summary>公钥,SPKI 的 DER 编码再转 base64。</summary>
    public required string PublicKeySpki { get; set; }

    /// <summary>给人看的名字。</summary>
    public required string Label { get; set; }

    /// <summary>状态,取值见 <see cref="SalesReporterStatus" />。</summary>
    public string Status { get; set; } = SalesReporterStatus.Active;

    /// <summary>登记时间(UTC)。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime AddedAt { get; set; }

    /// <summary>登记人的身份主体。</summary>
    public required string AddedBySubject { get; set; }

    /// <summary>吊销时间(UTC)。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime? RevokedAt { get; set; }

    /// <summary>吊销人的身份主体。</summary>
    public string? RevokedBySubject { get; set; }

    /// <summary>吊销原因。</summary>
    public string? RevokeReason { get; set; }
}

/// <summary>上报公钥的状态。</summary>
public static class SalesReporterStatus
{
    /// <summary>可用。</summary>
    public const string Active = "active";

    /// <summary>已吊销,用它签的上报一律拒绝。吊销不可恢复。</summary>
    public const string Revoked = "revoked";
}

/// <summary>
/// 结算单:一个插件、一个账期、一个币种一张。开发者自己收款,单上的佣金是他**应付给平台**的数。
/// 合计只在出单时算一次、写一次,之后不再变。
/// </summary>
public sealed class SalesStatement
{
    /// <summary>主键 <c>{pluginId}:{period}:{currency}</c>,见 <see cref="MakeId" />。</summary>
    [BsonId(IdGenerator = typeof(StringObjectIdGenerator))]
    public required string Id { get; set; }

    /// <summary>所属插件 id。</summary>
    public required string PluginId { get; set; }

    /// <summary>账期,<c>yyyy-MM</c>。</summary>
    public required string Period { get; set; }

    /// <summary>币种,ISO 4217 三位大写。</summary>
    public required string Currency { get; set; }

    /// <summary>账期的结束时刻(UTC,不含)。出单时算定存下,之后改时区配置也不影响这张单。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime PeriodEnd { get; set; }

    /// <summary>状态,取值见 <see cref="SalesStatementStatus" />,只能依次前进。</summary>
    public string Status { get; set; } = SalesStatementStatus.Building;

    /// <summary>出单那一刻的插件归属人身份主体(快照)。</summary>
    public required string OwnerSubject { get; set; }

    /// <summary>出单那一刻的归属人展示名(快照)。</summary>
    public string? OwnerName { get; set; }

    /// <summary>销售笔数。</summary>
    public int SaleCount { get; set; }

    /// <summary>退款笔数。</summary>
    public int RefundCount { get; set; }

    /// <summary>销售总额,最小货币单位,恒不小于 0。</summary>
    public long GrossMinor { get; set; }

    /// <summary>退款总额,最小货币单位,恒不小于 0。</summary>
    public long RefundedMinor { get; set; }

    /// <summary>佣金净额(销售佣金减去冲回)。账期内退款多于销售时**会是负数**。</summary>
    public long CommissionMinor { get; set; }

    /// <summary>创建时间(UTC)。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime CreatedAt { get; set; }

    /// <summary>建单人的身份主体。</summary>
    public required string CreatedBySubject { get; set; }

    /// <summary>出单完成时间(UTC)。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime? IssuedAt { get; set; }

    /// <summary>出完这张单的人的身份主体。通常就是建单人;补完别人断掉的单时两者不同。</summary>
    public string? IssuedBySubject { get; set; }

    /// <summary>标记已结的时间(UTC)。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime? SettledAt { get; set; }

    /// <summary>标记已结的人的身份主体。</summary>
    public string? SettledBySubject { get; set; }

    /// <summary>开发者付款的凭证号。</summary>
    public string? PaymentRef { get; set; }

    /// <summary>结算备注。</summary>
    public string? SettleNote { get; set; }

    /// <summary>拼主键:同一插件、账期、币种只能有一张,重复出单撞 <c>_id</c>。</summary>
    public static string MakeId(string pluginId, string period, string currency) => $"{pluginId}:{period}:{currency}";
}

/// <summary>结算单的状态:<c>building</c> → <c>issued</c> → <c>settled</c>,不能跳步也不能后退。</summary>
public static class SalesStatementStatus
{
    /// <summary>正在归集账行,合计还没写。出单中途断掉会停在这里,重发同一请求即可补完。</summary>
    public const string Building = "building";

    /// <summary>已出单,合计已定,等待开发者付款。</summary>
    public const string Issued = "issued";

    /// <summary>已结(平台已收到款),终态。</summary>
    public const string Settled = "settled";
}
