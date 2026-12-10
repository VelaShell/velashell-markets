/**
 * umi 的 `useRequest` 有一个必须知道的默认行为:它会给 ahooks 传
 * `formatResult: (result) => result?.data`,也就是**再往里取一层 `data`**。
 *
 * 那是给"响应体包一层 { data }"的后端准备的。本项目的接口直接返回负载
 * (统一错误处理里已经把 axios 的 response 拆开了),再取一层就成了 `undefined` ——
 * 页面上表现为"接口明明有数据,列表却永远是空的",而且不报任何错。
 *
 * 所以每个 `useRequest` 都要显式写 `formatResult: keepResult` 把它顶掉。
 * 顺带一个好处:带 formatResult 的那条重载能正确推出 `data` 的类型,
 * 不写的话 `data` 会退化成 `{}`,后面每处访问字段都要 as 一下。
 */
export const keepResult = <T>(result: T): T => result;

/** 失败应答里前端会用到的字段。 */
export type ErrorBody = { error?: string; detail?: string; title?: string; code?: string; notBefore?: string };

/** 带 skipErrorHandler 的请求失败后,取出服务端的应答体;没收到应答时是空对象。 */
export function errorBody(error: unknown): ErrorBody {
  const data = (error as { response?: { data?: unknown } } | undefined)?.response?.data;
  return data && typeof data === 'object' ? (data as ErrorBody) : {};
}

/**
 * 写失败了,但其实可能已经写进去:服务端说没能确认(5xx),或者干脆没收到应答。
 * 这时既不能说成功也不能说失败,只能请人刷新后再看。
 */
export function maybeWritten(error: unknown): boolean {
  const status = (error as { response?: { status?: number } } | undefined)?.response?.status;
  return status === undefined || status >= 500;
}

/** 带 skipErrorHandler 的请求失败后,取出那句给人看的话。 */
export function errorText(error: unknown): string {
  const { error: text, detail, title } = errorBody(error);
  return text || detail || title || '请求失败,请稍后重试。';
}
