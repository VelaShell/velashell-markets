import { SalesOrderTable } from '@/components';
import { voidOrder } from '@/services/sales';
import { App, Drawer } from 'antd';
import { askReason } from '../askReason';
import type { SalesTarget } from './target';

/** 一个插件的订单,可以作废还没进结算单的。 */
export default function OrdersDrawer({ target, onClose, onChanged }: { target: SalesTarget | null; onClose: () => void; onChanged: () => void }) {
  const api = App.useApp();

  const askVoid = (pluginId: string, order: SalesAPI.Order, reload: () => void) =>
    askReason(
      api,
      {
        title: `作废订单 ${order.orderRef}`,
        danger: '不可撤销:作废之后这张订单不再计入结算,也不能恢复。',
        description: '原因会给插件作者看到。上报方之后再为这个订单号报来的销售与退款都会被拒;用来清理伪造或误报的订单。',
        placeholder: '作废原因(插件作者会看到)',
        okText: '确认作废',
      },
      async (reason) => {
        try {
          await voidOrder(pluginId, order.orderRef, reason);
          api.message.success('订单已作废');
        } finally {
          // 没成也刷新:服务端说「没能确认」时,其实可能已经作废了。
          reload();
          onChanged();
        }
      },
    );

  return (
    <Drawer title={target ? `订单 · ${target.displayName}` : ''} size={1080} open={!!target} onClose={onClose} destroyOnHidden>
      {target ? <SalesOrderTable key={target.id} pluginId={target.id} onVoid={(order, reload) => askVoid(target.id, order, reload)} /> : null}
    </Drawer>
  );
}
