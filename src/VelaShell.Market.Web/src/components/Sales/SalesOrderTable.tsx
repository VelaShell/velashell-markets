import Chip from '@/components/Chip';
import { SALES_LINE_TAG, SALES_ORDER_SCOPES, SALES_ORDER_SCOPE_FLAG, SALES_PAGE_SIZE, type SalesOrderScope, type TagPreset } from '@/configs';
import { usePagedTable } from '@/hooks';
import { getSalesOrders } from '@/services/sales';
import { formatBps, formatDateTime } from '@/utils/format';
import { ReloadOutlined } from '@ant-design/icons';
import { Button, Empty, Segmented, Space, Table, Typography, type TableColumnsType } from 'antd';
import SalesAmount from './SalesAmount';

type Filters = { scope: SalesOrderScope };

/** 订单走到哪一步。一张订单的销售与退款可能分在不同的结算单里,所以有「部分」这一档。 */
function orderState(order: SalesAPI.Order): TagPreset {
  if (order.voidedAt) return { tone: 'danger', text: '已作废', tip: order.voidReason ?? undefined };
  const stamped = order.lines.filter((line) => line.statementId).length;
  if (stamped === 0) return { tone: 'neutral', text: '未出单' };
  if (stamped < order.lines.length) return { tone: 'warn', text: '部分出单', tip: '有账行还没进结算单,会进下一张' };
  return { tone: 'ok', text: '已出单' };
}

/** 能不能作废:没作废过,并且没有任何一行进了结算单。 */
const canVoid = (order: SalesAPI.Order) => !order.voidedAt && order.lines.every((line) => !line.statementId);

/** 展开行:这张订单的销售与每一笔退款。 */
function OrderLines({ order }: { order: SalesAPI.Order }) {
  const columns: TableColumnsType<SalesAPI.OrderLine> = [
    {
      title: '类型',
      width: 80,
      render: (_, line) => <Chip tone={SALES_LINE_TAG[line.kind]?.tone}>{SALES_LINE_TAG[line.kind]?.text ?? line.kind}</Chip>,
    },
    { title: '金额', width: 130, align: 'right', render: (_, line) => <SalesAmount minor={line.amountMinor} currency={order.currency} /> },
    { title: '佣金', width: 130, align: 'right', render: (_, line) => <SalesAmount minor={line.commissionMinor} currency={order.currency} /> },
    { title: '入账时间', dataIndex: 'postedAt', width: 170, render: formatDateTime },
    { title: '上报的发生时间', dataIndex: 'occurredAt', width: 170, render: formatDateTime },
    { title: '上报密钥', dataIndex: 'keyId', render: (value: string) => <span className="mono">{value}</span> },
    { title: '结算单', dataIndex: 'statementId', render: (value: string | null) => (value ? <span className="mono">{value}</span> : <Typography.Text type="secondary">未出单</Typography.Text>) },
  ];
  return (
    <Space orientation="vertical" size={8} style={{ width: '100%' }}>
      {order.voidedAt ? (
        <Typography.Text type="danger">
          已于 {formatDateTime(order.voidedAt)} 作废,不再计入结算:{order.voidReason}
        </Typography.Text>
      ) : null}
      <Table<SalesAPI.OrderLine> rowKey="key" size="small" pagination={false} scroll={{ x: 900 }} dataSource={order.lines} columns={columns} />
    </Space>
  );
}

interface SalesOrderTableProps {
  pluginId: string;
  /** 给了就多一列「作废」;第二个参数用来在作废之后刷新列表。 */
  onVoid?: (order: SalesAPI.Order, reload: () => void) => void;
}

/** 一个插件的订单表。归属人与审核员看的是同一份,差别只在能不能作废。 */
export default function SalesOrderTable({ pluginId, onVoid }: SalesOrderTableProps) {
  const { rows, loading, error, filters, setFilters, reload, pagination } = usePagedTable<SalesAPI.Order, Filters>(
    ({ scope, page, size }) => getSalesOrders(pluginId, { open: SALES_ORDER_SCOPE_FLAG[scope], page, size }),
    { scope: '全部' },
    SALES_PAGE_SIZE,
  );

  const columns: TableColumnsType<SalesAPI.Order> = [
    {
      title: '订单',
      render: (_, row) => (
        <Space orientation="vertical" size={0}>
          <span className="mono">{row.orderRef}</span>
          {row.sku ? (
            <Typography.Text type="secondary" style={{ fontSize: 12 }}>
              {row.sku}
            </Typography.Text>
          ) : null}
        </Space>
      ),
    },
    { title: '金额', width: 120, align: 'right', render: (_, row) => <SalesAmount minor={row.grossMinor} currency={row.currency} /> },
    { title: '已退款', width: 120, align: 'right', render: (_, row) => (row.refundedMinor > 0 ? <SalesAmount minor={-row.refundedMinor} currency={row.currency} /> : '—') },
    { title: '比例', width: 80, align: 'right', render: (_, row) => formatBps(row.rateBps) },
    {
      title: '净佣金',
      width: 120,
      align: 'right',
      // 作废的订单不再计佣金,照数显示会让人以为还要结。
      render: (_, row) => (row.voidedAt ? '—' : <SalesAmount minor={row.commissionMinor - row.refundedCommissionMinor} currency={row.currency} />),
    },
    {
      title: '状态',
      width: 100,
      render: (_, row) => {
        const state = orderState(row);
        return (
          <Chip tone={state.tone} title={state.tip}>
            {state.text}
          </Chip>
        );
      },
    },
    { title: '入账于', dataIndex: 'createdAt', width: 170, render: formatDateTime },
    ...(onVoid
      ? [
          {
            title: '',
            width: 80,
            render: (_: unknown, row: SalesAPI.Order) => (
              <Button size="small" danger disabled={!canVoid(row)} onClick={() => onVoid(row, reload)}>
                作废
              </Button>
            ),
          },
        ]
      : []),
  ];

  return (
    <>
      <Space style={{ width: '100%', justifyContent: 'space-between', marginBottom: 12 }} wrap>
        <Segmented value={filters.scope} options={SALES_ORDER_SCOPES as unknown as string[]} onChange={(value) => setFilters({ scope: value as SalesOrderScope })} />
        <Button icon={<ReloadOutlined />} onClick={reload} loading={loading}>
          刷新
        </Button>
      </Space>
      <Table<SalesAPI.Order>
        rowKey="orderRef"
        size="small"
        loading={loading}
        columns={columns}
        dataSource={rows}
        scroll={{ x: 960 }}
        locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={error ? '订单没有读出来,请刷新重试' : '没有订单'} /> }}
        expandable={{ expandedRowRender: (row) => <OrderLines order={row} /> }}
        pagination={{ ...pagination, showTotal: (n) => `共 ${n} 张订单` }}
      />
    </>
  );
}
