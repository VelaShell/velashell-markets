import { SalesAmount, SalesOrderTable, SalesStatementLines, salesStatementColumns, salesStatementRowClass } from '@/components';
import { SALES_PAGE_SIZE } from '@/configs';
import { usePagedTable } from '@/hooks';
import { getSalesStatements, getSalesSummary } from '@/services/sales';
import { formatBps, formatDateTime, formatRate } from '@/utils/format';
import { keepResult } from '@/utils/request';
import { ReloadOutlined } from '@ant-design/icons';
import { useRequest } from '@umijs/max';
import { Alert, Button, Drawer, Empty, Skeleton, Space, Table, Tabs, Typography } from 'antd';
import type { ReactNode } from 'react';

interface SalesDrawerProps {
  /** 正在看的插件;为 null 时抽屉关闭。 */
  plugin: MeAPI.MyPlugin | null;
  onClose: () => void;
}

/** 一张数卡。币种之间不换算,有几个币种就列几行。 */
function StatCard({ title, note, rows }: { title: string; note: string; rows: { currency: string; minor: number; sub: ReactNode }[] }) {
  return (
    <div className="sales-stat">
      <span className="sales-stat-title">{title}</span>
      {rows.length === 0 ? (
        <span className="sales-stat-empty">暂无</span>
      ) : (
        rows.map((row) => (
          <div key={row.currency} className="sales-stat-row">
            <b>
              <SalesAmount minor={row.minor} currency={row.currency} />
            </b>
            <span>{row.sub}</span>
          </div>
        ))
      )}
      <span className="sales-stat-note">{note}</span>
    </div>
  );
}

/** 三张数卡 + 当前比例。读不出来时明说,不能拿 0 充数。 */
function Summary({ pluginId }: { pluginId: string }) {
  const { data, loading, refresh } = useRequest(() => getSalesSummary(pluginId), { formatResult: keepResult, onError: () => undefined });

  if (!data) {
    return loading ? (
      <Skeleton active paragraph={{ rows: 3 }} />
    ) : (
      <Alert
        type="error"
        showIcon
        title="概览没有读出来"
        action={
          <Button size="small" onClick={refresh}>
            重试
          </Button>
        }
      />
    );
  }

  return (
    <Space orientation="vertical" size={12} style={{ width: '100%' }}>
      <div className="sales-stats">
        <StatCard
          title="未结销售"
          note="还没进结算单的销售额"
          rows={data.open.map((t) => ({
            currency: t.currency,
            minor: t.grossMinor,
            sub: (
              <>
                {t.saleCount} 笔 · 净佣金 <SalesAmount minor={t.commissionMinor} currency={t.currency} />
              </>
            ),
          }))}
        />
        <StatCard title="未结退款" note="还没进结算单的退款额" rows={data.open.map((t) => ({ currency: t.currency, minor: -t.refundedMinor, sub: `${t.refundCount} 笔` }))} />
        <StatCard
          title="应付平台佣金"
          note="已出单、还没结清的结算单合计;负数是平台欠你的"
          rows={data.payable.map((t) => ({ currency: t.currency, minor: t.commissionMinor, sub: `${t.statementCount} 张结算单` }))}
        />
      </div>
      <Typography.Text type="secondary">
        销售款由你自己收,再按结算单把佣金付给平台。当前佣金比例 <b>{formatRate(data.rateBps)}</b>
        {data.nextRate ? (
          <>
            ,{formatDateTime(data.nextRate.effectiveFrom)} 起改为 <b>{formatBps(data.nextRate.rateBps)}</b>
          </>
        ) : null}
        。比例按订单入账那一刻算,之后改比例不影响已入账的订单。
      </Typography.Text>
    </Space>
  );
}

/** 结算单表。 */
function StatementTable({ pluginId }: { pluginId: string }) {
  const { rows, loading, error, reload, pagination } = usePagedTable<SalesAPI.Statement, object>((params) => getSalesStatements(pluginId, params), {}, SALES_PAGE_SIZE);
  return (
    <>
      <div style={{ textAlign: 'right', marginBottom: 12 }}>
        <Button icon={<ReloadOutlined />} onClick={reload} loading={loading}>
          刷新
        </Button>
      </div>
      <Table<SalesAPI.Statement>
        rowKey="id"
        size="small"
        loading={loading}
        columns={salesStatementColumns<SalesAPI.Statement>()}
        dataSource={rows}
        rowClassName={salesStatementRowClass}
        scroll={{ x: 900 }}
        locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={error ? '结算单没有读出来,请刷新重试' : '还没有结算单'} /> }}
        expandable={{
          rowExpandable: (row) => row.status !== 'building',
          expandedRowRender: (row) => <SalesStatementLines pluginId={pluginId} statement={row} />,
        }}
        pagination={{ ...pagination, showTotal: (n) => `共 ${n} 张结算单` }}
      />
    </>
  );
}

/** 归属人看自己一个插件的销售与结算。只读:比例、密钥、结算都由审核员管。 */
export default function SalesDrawer({ plugin, onClose }: SalesDrawerProps) {
  return (
    <Drawer title={plugin ? `销售 · ${plugin.displayName}` : ''} size={1040} open={!!plugin} onClose={onClose} destroyOnHidden>
      {plugin ? (
        <Space key={plugin.id} orientation="vertical" size={20} style={{ width: '100%' }}>
          <Summary pluginId={plugin.id} />
          <Tabs
            destroyOnHidden
            items={[
              { key: 'orders', label: '订单', children: <SalesOrderTable pluginId={plugin.id} /> },
              { key: 'statements', label: '结算单', children: <StatementTable pluginId={plugin.id} /> },
            ]}
          />
        </Space>
      ) : null}
    </Drawer>
  );
}
