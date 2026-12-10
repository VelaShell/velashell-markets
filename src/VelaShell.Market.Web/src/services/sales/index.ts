import { request } from '@umijs/max';

/** 商店有没有启用销售分成。它只决定露不露入口,失败就当没启用,不弹提示。 */
export async function getSalesSettings() {
  return request<SalesAPI.Settings>('/api/me/sales/settings', { method: 'GET', skipErrorHandler: true });
}

// ---- 单个插件的账(归属人与审核员都能看) ------------------------------------

/** 一个插件的销售概览:比例、未结合计、应付平台的佣金。 */
export async function getSalesSummary(pluginId: string) {
  return request<SalesAPI.Summary>(`/api/plugins/${pluginId}/sales/summary`, { method: 'GET' });
}

/** 一个插件的订单,新的在前。 */
export async function getSalesOrders(pluginId: string, params: SalesAPI.OrderQuery) {
  return request<SalesAPI.Page<SalesAPI.Order>>(`/api/plugins/${pluginId}/sales/orders`, { method: 'GET', params });
}

/** 一个插件的结算单,账期近的在前。 */
export async function getSalesStatements(pluginId: string, params: { page?: number; size?: number }) {
  return request<SalesAPI.Page<SalesAPI.Statement>>(`/api/plugins/${pluginId}/sales/statements`, { method: 'GET', params });
}

/** 一张结算单与它收的账行。 */
export async function getSalesStatement(pluginId: string, statementId: string, params: { page?: number; size?: number }) {
  return request<SalesAPI.StatementDetail>(`/api/plugins/${pluginId}/sales/statements/${encodeURIComponent(statementId)}`, { method: 'GET', params });
}

// ---- 审核台 ----------------------------------------------------------------

/** 登记过密钥或设过比例的全部插件(不分页)。 */
export async function getManagedPlugins() {
  return request<SalesAPI.ManagedPlugin[]>('/api/moderation/sales/plugins', { method: 'GET' });
}

/** 一个插件的上报密钥,含已吊销的。 */
export async function getReporters(pluginId: string) {
  return request<SalesAPI.Reporters>(`/api/moderation/sales/plugins/${pluginId}/reporters`, { method: 'GET' });
}

/** 登记一把上报公钥。 */
export async function addReporter(pluginId: string, data: SalesAPI.ReporterRequest) {
  return request<SalesAPI.Reporter>(`/api/moderation/sales/plugins/${pluginId}/reporters`, { method: 'POST', data });
}

/** 吊销一把上报密钥。不可逆。 */
export async function revokeReporter(pluginId: string, keyId: string, reason: string) {
  return request(`/api/moderation/sales/plugins/${pluginId}/reporters/${keyId}/revoke`, { method: 'POST', data: { reason } });
}

/** 一个插件的比例历史。 */
export async function getRates(pluginId: string) {
  return request<SalesAPI.Rates>(`/api/moderation/sales/plugins/${pluginId}/rates`, { method: 'GET' });
}

/** 加一条比例。只增不改。 */
export async function addRate(pluginId: string, data: SalesAPI.RateRequest) {
  return request(`/api/moderation/sales/plugins/${pluginId}/rates`, { method: 'POST', data });
}

/** 作废一张还没进结算单的订单。不可逆。 */
export async function voidOrder(pluginId: string, orderRef: string, reason: string) {
  return request(`/api/moderation/sales/plugins/${pluginId}/orders/void`, { method: 'POST', data: { orderRef, reason } });
}

/** 全部插件的结算单,账期近的在前。 */
export async function getManagedStatements(params: SalesAPI.StatementQuery) {
  return request<SalesAPI.Page<SalesAPI.ManagedStatement>>('/api/moderation/sales/statements', { method: 'GET', params });
}

/** 给一个账期出结算单。可重入:断在半路就原样再发一次。失败由页面自己呈现。 */
export async function issueStatements(period: string) {
  return request<SalesAPI.IssueResult>('/api/moderation/sales/statements', { method: 'POST', data: { period }, skipErrorHandler: true });
}

/** 标记一张结算单已结。不可逆。失败由页面自己呈现 —— 其中一种的意思是「先别收」,不能一闪而过。 */
export async function settleStatement(statementId: string, data: SalesAPI.SettleRequest) {
  return request<SalesAPI.ManagedStatement>(`/api/moderation/sales/statements/${encodeURIComponent(statementId)}/settle`, { method: 'POST', data, skipErrorHandler: true });
}
