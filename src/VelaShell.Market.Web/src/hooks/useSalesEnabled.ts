import { getSalesSettings } from '@/services/sales';
import { keepResult } from '@/utils/request';
import { useRequest } from '@umijs/max';

/**
 * 商店有没有启用销售分成。没启用、问不到、还没问完都是 false ——
 * 给一个点进去只会 404 的入口,不如不给。
 *
 * @param ready 为 false 时先不问:看不到入口的人不必多一次请求。
 */
export function useSalesEnabled(ready = true): boolean {
  const { data } = useRequest(getSalesSettings, { formatResult: keepResult, ready, onError: () => undefined });
  return !!data?.enabled;
}
