/**
 * 销售分成域:订单、结算单。对应 services/sales。
 *
 * 金额一律是**最小货币单位的整数**(后缀 Minor),比例是万分之一(后缀 Bps,1000 = 10%)。
 * 要显示时过 utils/format 的 formatMinor / formatBps,不要自己除。
 */
declare namespace SalesAPI {
  /** 商店有没有启用销售分成。没启用时前端一处都不露。 */
  type Settings = {
    enabled: boolean;
  };

  type Page<T> = {
    total: number;
    page: number;
    size: number;
    items: T[];
  };

  /** 已经约好、还没生效的下一条比例。 */
  type NextRate = {
    rateBps: number;
    effectiveFrom: string;
  };

  /** 一个币种还没进结算单的合计。refundedMinor 是正数;commissionMinor 是净额,可为负。 */
  type OpenTotals = {
    currency: string;
    saleCount: number;
    refundCount: number;
    grossMinor: number;
    refundedMinor: number;
    commissionMinor: number;
  };

  /** 一个币种已出未结的结算单合计:开发者应付给平台、还没付的佣金。 */
  type PayableTotals = {
    currency: string;
    statementCount: number;
    commissionMinor: number;
  };

  type Summary = {
    pluginId: string;
    /** 现在生效的比例;没设过是 null,与设成 0 不是一回事。 */
    rateBps: number | null;
    nextRate: NextRate | null;
    /** 现在能上报的密钥指纹。 */
    activeKeyIds: string[];
    open: OpenTotals[];
    payable: PayableTotals[];
  };

  type LineKind = 'sale' | 'refund';

  /** 一条账行。退款行的两个金额是负的。 */
  type OrderLine = {
    key: string;
    kind: LineKind;
    amountMinor: number;
    commissionMinor: number;
    /** 上报方说的发生时间,只供参考;记账认 postedAt。 */
    occurredAt: string;
    postedAt: string;
    keyId: string;
    eventId: string;
    /** 收它的结算单;还没出单时为空。 */
    statementId: string | null;
  };

  type Order = {
    orderRef: string;
    currency: string;
    grossMinor: number;
    /** 入账那一刻的比例,之后改比例不影响它。 */
    rateBps: number;
    /** 销售佣金,不含退款冲回。 */
    commissionMinor: number;
    /** 累计已退,正数。 */
    refundedMinor: number;
    /** 累计已冲回的佣金,正数。 */
    refundedCommissionMinor: number;
    sku: string | null;
    createdAt: string;
    voidedAt: string | null;
    voidReason: string | null;
    lines: OrderLine[];
  };

  type OrderQuery = {
    /** true = 还有账行没进结算单;false = 其余;不填 = 全部。 */
    open?: boolean;
    page?: number;
    size?: number;
  };

  /** building = 出到一半断了,五个合计都还是 0,不是真数。 */
  type StatementStatus = 'building' | 'issued' | 'settled';

  type Statement = {
    id: string;
    /** 账期,yyyy-MM。 */
    period: string;
    currency: string;
    periodEnd: string;
    status: StatementStatus;
    saleCount: number;
    refundCount: number;
    grossMinor: number;
    refundedMinor: number;
    /** 开发者应付给平台的佣金净额,退款多于销售时是负的。 */
    commissionMinor: number;
    createdAt: string;
    issuedAt: string | null;
    settledAt: string | null;
    paymentRef: string | null;
  };

  /** 结算单名下的一条账行。 */
  type StatementLine = {
    orderRef: string;
    sku: string | null;
    rateBps: number;
    key: string;
    kind: LineKind;
    amountMinor: number;
    commissionMinor: number;
    occurredAt: string;
    postedAt: string;
  };

  type StatementDetail = {
    statement: Statement;
    lines: Page<StatementLine>;
  };

  // ---- 审核台 ----------------------------------------------------------------

  /** 登记过密钥或设过比例的插件。 */
  type ManagedPlugin = {
    pluginId: string;
    displayName: string;
    ownerSubject: string | null;
    ownerName: string | null;
    /** 现在生效的比例;没设过是 null,与设成 0 不是一回事。 */
    rateBps: number | null;
    nextRate: NextRate | null;
    activeReporters: number;
    totalReporters: number;
    open: OpenTotals[];
  };

  /** 一把上报密钥。只有指纹,没有公钥原文 —— 指纹由公钥算出,与上报方核对它就够了。 */
  type Reporter = {
    keyId: string;
    label: string;
    status: 'active' | 'revoked';
    addedAt: string;
    addedBySubject: string;
    revokedAt: string | null;
    revokedBySubject: string | null;
    revokeReason: string | null;
  };

  type Reporters = {
    /** 每个插件同时可用的密钥上限。 */
    maxActive: number;
    items: Reporter[];
  };

  type ReporterRequest = {
    label: string;
    publicKeyPem: string;
  };

  type Rate = {
    rateBps: number;
    effectiveFrom: string;
    state: 'upcoming' | 'current' | 'past';
    setAt: string;
    setBySubject: string;
    note: string | null;
  };

  type Rates = {
    /** 没设过(或只约了将来的)是 null,这时登记不了上报密钥。 */
    currentRateBps: number | null;
    /** 生效晚的在前。 */
    items: Rate[];
  };

  type RateRequest = {
    rateBps: number;
    /** 从什么时候起生效,**unix 秒**;不填 = 立即。不许追溯。 */
    effectiveFrom?: number;
    note?: string;
  };

  /** 审核台看到的结算单,比归属人多出「谁」与结算备注。 */
  type ManagedStatement = Statement & {
    pluginId: string;
    ownerSubject: string;
    ownerName: string | null;
    createdBySubject: string;
    /** 出完它的人;补完别人断掉的单时,与建单的人不是同一个。 */
    issuedBySubject: string | null;
    settledBySubject: string | null;
    settleNote: string | null;
  };

  type StatementQuery = {
    period?: string;
    status?: StatementStatus;
    page?: number;
    size?: number;
  };

  type IssueFailure = {
    pluginId: string;
    period: string;
    currency: string;
    error: string;
  };

  type IssueResult = {
    period: string;
    /** 这一次出完的单,可能含更早账期、上次断掉没出完的;没有新的可出时是空的。 */
    completed: string[];
    /** 没出成的。非空必须显眼地显示出来。 */
    failures: IssueFailure[];
    statements: ManagedStatement[];
  };

  type SettleRequest = {
    paymentRef: string;
    note?: string;
  };
}
