import Chip from '@/components/Chip';
import { SALES_LINE_TAG, SALES_PAGE_SIZE } from '@/configs';
import { usePagedTable } from '@/hooks';
import { getSalesStatement } from '@/services/sales';
import { formatBps, formatDateTime } from '@/utils/format';
import { Empty, Table, Typography } from 'antd';
import SalesAmount from './SalesAmount';

/** 一张结算单收了哪些账行。放在结算单表的展开行里,展开时才去取。 */
export default function SalesStatementLines({ pluginId, statement }: { pluginId: string; statement: SalesAPI.Statement }) {
  const { rows, loading, error, pagination } = usePagedTable<SalesAPI.StatementLine, object>(
    async ({ page, size }) => (await getSalesStatement(pluginId, statement.id, { page, size })).lines,
    {},
    SALES_PAGE_SIZE,
  );

  return (
    <Table<SalesAPI.StatementLine>
      rowKey={(line) => `${line.orderRef}:${line.key}`}
      size="small"
      loading={loading}
      dataSource={rows}
      scroll={{ x: 760 }}
      locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={error ? '明细没有读出来,收起再展开重试' : '没有账行'} /> }}
      pagination={{ ...pagination, showTotal: (n) => `共 ${n} 行` }}
      columns={[
        {
          title: '订单',
          render: (_, line) => (
            <>
              <span className="mono">{line.orderRef}</span>
              {line.sku ? (
                <Typography.Text type="secondary" style={{ fontSize: 12, marginInlineStart: 8 }}>
                  {line.sku}
                </Typography.Text>
              ) : null}
            </>
          ),
        },
        {
          title: '类型',
          width: 80,
          render: (_, line) => <Chip tone={SALES_LINE_TAG[line.kind]?.tone}>{SALES_LINE_TAG[line.kind]?.text ?? line.kind}</Chip>,
        },
        { title: '金额', width: 130, align: 'right', render: (_, line) => <SalesAmount minor={line.amountMinor} currency={statement.currency} /> },
        { title: '比例', width: 80, align: 'right', render: (_, line) => formatBps(line.rateBps) },
        { title: '佣金', width: 130, align: 'right', render: (_, line) => <SalesAmount minor={line.commissionMinor} currency={statement.currency} /> },
        { title: '入账时间', dataIndex: 'postedAt', width: 170, render: formatDateTime },
      ]}
    />
  );
}
