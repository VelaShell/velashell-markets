import type { TagPreset } from './market';

/** 销售分成的展示常量。 */

/** 订单、结算单、账行列表默认一页 10 行:它们大多在抽屉或展开行里,太长反而看不到头。 */
export const SALES_PAGE_SIZE = 10;

/** 结算单的状态。 */
export const STATEMENT_STATUS_TAG: Record<SalesAPI.StatementStatus, TagPreset> = {
  building: { tone: 'warn', text: '没出完', tip: '出单时中途断了,合计还没算出来' },
  issued: { tone: 'accent', text: '待结算', tip: '合计已定,等待结清' },
  settled: { tone: 'ok', text: '已结' },
};

/** 账行的种类。 */
export const SALES_LINE_TAG: Record<SalesAPI.LineKind, TagPreset> = {
  sale: { tone: 'neutral', text: '销售' },
  refund: { tone: 'warn', text: '退款' },
};

/** 订单列表的筛选。中文既当值又当显示文本,Segmented 直接吃。 */
export const SALES_ORDER_SCOPES = ['全部', '未出单', '已出单或作废'] as const;
export type SalesOrderScope = (typeof SALES_ORDER_SCOPES)[number];
export const SALES_ORDER_SCOPE_FLAG: Record<SalesOrderScope, boolean | undefined> = {
  全部: undefined,
  未出单: true,
  已出单或作废: false,
};

/** 一条比例的状态。 */
export const SALES_RATE_STATE_TAG: Record<SalesAPI.Rate['state'], TagPreset> = {
  upcoming: { tone: 'accent', text: '还没生效' },
  current: { tone: 'ok', text: '生效中' },
  past: { tone: 'neutral', text: '已过去' },
};
