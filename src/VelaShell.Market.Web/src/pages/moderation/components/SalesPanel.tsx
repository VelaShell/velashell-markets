import { SalesAmount, SalesStatementLines, salesStatementColumns, salesStatementRowClass } from '@/components';
import { SALES_PAGE_SIZE, STATEMENT_STATUS_TAG } from '@/configs';
import { usePagedTable } from '@/hooks';
import { getModeratedPlugins } from '@/services/moderation';
import { getManagedPlugins, getManagedStatements, issueStatements } from '@/services/sales';
import { formatBps, formatDateTime, formatRate } from '@/utils/format';
import { errorBody, errorText, keepResult, maybeWritten } from '@/utils/request';
import { FileDoneOutlined, ReloadOutlined } from '@ant-design/icons';
import { useRequest } from '@umijs/max';
import { Alert, App, Button, DatePicker, Empty, Select, Space, Table, Typography, type TableColumnsType } from 'antd';
import dayjs, { type Dayjs } from 'dayjs';
import { useState } from 'react';
import OrdersDrawer from './sales/OrdersDrawer';
import RatesModal from './sales/RatesModal';
import ReportersDrawer from './sales/ReportersDrawer';
import SettleModal from './sales/SettleModal';
import type { SalesTarget } from './sales/target';

type Filters = { period?: string; status?: SalesAPI.StatementStatus };

/** 点开了哪个插件的哪一件事。 */
type Opened = { kind: 'rates' | 'reporters' | 'orders'; target: SalesTarget };

const PERIOD_FORMAT = 'YYYY-MM';

/** 还没过完的月份不能出单。商店按自己的时区切月,差的那几个小时由服务端拦。 */
const isUnfinishedMonth = (date: Dayjs) => !date.isBefore(dayjs(), 'month');

const targetOf = (row: SalesAPI.ManagedPlugin): SalesTarget => ({ id: row.pluginId, displayName: row.displayName });

/** 从全部插件里挑一个。插件表里只有已经参与分成的,第一次开通得从这里找。 */
function PluginPicker({ value, onChange }: { value: SalesTarget | null; onChange: (value: SalesTarget | null) => void }) {
  const { data, loading, run } = useRequest((q: string) => getModeratedPlugins({ q: q || undefined, size: 20 }), {
    manual: true,
    debounceInterval: 300,
    formatResult: keepResult,
    onError: () => undefined,
  });
  return (
    <Select
      allowClear
      showSearch={{ filterOption: false, onSearch: run }}
      loading={loading}
      placeholder="给别的插件开通"
      style={{ width: 280 }}
      value={value?.id}
      onFocus={() => run('')}
      onChange={(id?: string) => {
        const plugin = data?.items.find((p) => p.id === id);
        onChange(plugin ? { id: plugin.id, displayName: plugin.displayName } : null);
      }}
      options={(data?.items ?? (value ? [value] : [])).map((p) => ({ value: p.id, label: `${p.displayName}(${p.id})` }))}
    />
  );
}

/**
 * 销售分成:比例、上报密钥、订单、结算单。
 *
 * 这里的动作几乎都不可逆(账是只增不改的),所以每一个都先把后果说清楚再做。
 */
export default function SalesPanel() {
  const api = App.useApp();
  const [opened, setOpened] = useState<Opened | null>(null);
  const [picked, setPicked] = useState<SalesTarget | null>(null);
  const [settling, setSettling] = useState<SalesAPI.ManagedStatement | null>(null);
  const [month, setMonth] = useState<Dayjs | null>(() => dayjs().subtract(1, 'month'));
  const [failures, setFailures] = useState<SalesAPI.IssueFailure[]>([]);

  const plugins = useRequest(getManagedPlugins, { formatResult: keepResult, onError: () => undefined });
  const statements = usePagedTable<SalesAPI.ManagedStatement, Filters>(getManagedStatements, {}, SALES_PAGE_SIZE);

  const reload = () => {
    plugins.refresh();
    statements.reload();
  };

  const issue = async (period: string) => {
    try {
      const result = await issueStatements(period);
      setFailures(result.failures);
      if (result.completed.length > 0) api.message.success(`出完 ${result.completed.length} 张结算单`);
      else if (result.failures.length === 0) api.message.info(`${period} 没有新的结算单可出`);
    } catch (error) {
      const { notBefore } = errorBody(error);
      api.modal.error({
        title: maybeWritten(error) ? `${period} 的结算单不确定出完没有` : `${period} 的结算单没出成`,
        content: notBefore ? `${errorText(error)}最早 ${formatDateTime(notBefore)} 可以出。` : errorText(error),
        okText: '知道了',
      });
    }
    // 断在半路也可能已经出了几张,所以成败都刷新。
    reload();
  };

  const askIssue = (period: string) =>
    api.modal.confirm({
      title: `出 ${period} 的结算单`,
      width: 520,
      content: (
        <Space orientation="vertical" size={12} style={{ width: '100%', marginTop: 8 }}>
          <Alert type="error" showIcon title="不可撤销:出单之后,合计与收进去的账行都不再变。" />
          <Typography.Text type="secondary">所有插件在这个账期结束前入账、还没出单的销售与退款都会收进去,每个插件每个币种一张。之后再发生的退款进下一张。</Typography.Text>
        </Space>
      ),
      okText: '出单',
      okButtonProps: { danger: true },
      cancelText: '取消',
      onOk: () => issue(period),
    });

  const pluginColumns: TableColumnsType<SalesAPI.ManagedPlugin> = [
    {
      title: '插件',
      render: (_, row) => (
        <Space orientation="vertical" size={2}>
          <Typography.Text strong>{row.displayName}</Typography.Text>
          <Typography.Text code style={{ fontSize: 12 }}>
            {row.pluginId}
          </Typography.Text>
        </Space>
      ),
    },
    { title: '归属人', width: 160, render: (_, row) => row.ownerName ?? row.ownerSubject ?? '—' },
    {
      title: '佣金比例',
      width: 190,
      render: (_, row) => (
        <Space orientation="vertical" size={0}>
          <b>{formatRate(row.rateBps)}</b>
          {row.nextRate ? (
            <Typography.Text type="secondary" style={{ fontSize: 12 }}>
              {formatDateTime(row.nextRate.effectiveFrom)} 起 {formatBps(row.nextRate.rateBps)}
            </Typography.Text>
          ) : null}
        </Space>
      ),
    },
    { title: '可用密钥', width: 100, render: (_, row) => `${row.activeReporters} 把` },
    {
      title: '未出单佣金',
      width: 240,
      render: (_, row) =>
        row.open.length === 0
          ? '—'
          : row.open.map((t) => (
              <div key={t.currency}>
                <SalesAmount minor={t.commissionMinor} currency={t.currency} />
                <Typography.Text type="secondary" style={{ fontSize: 12, marginInlineStart: 8 }}>
                  {t.saleCount} 笔销售、{t.refundCount} 笔退款
                </Typography.Text>
              </div>
            )),
    },
    {
      title: '操作',
      width: 250,
      render: (_, row) => (
        <Space size={4} wrap>
          <Button size="small" onClick={() => setOpened({ kind: 'rates', target: targetOf(row) })}>
            设比例
          </Button>
          <Button size="small" onClick={() => setOpened({ kind: 'reporters', target: targetOf(row) })}>
            上报密钥
          </Button>
          <Button size="small" onClick={() => setOpened({ kind: 'orders', target: targetOf(row) })}>
            订单
          </Button>
        </Space>
      ),
    },
  ];

  const statementColumns: TableColumnsType<SalesAPI.ManagedStatement> = [
    {
      title: '插件',
      render: (_, row) => (
        <Space orientation="vertical" size={2}>
          <Typography.Text code style={{ fontSize: 12 }}>
            {row.pluginId}
          </Typography.Text>
          <Typography.Text type="secondary" style={{ fontSize: 12 }}>
            {row.ownerName ?? row.ownerSubject}
          </Typography.Text>
        </Space>
      ),
    },
    ...salesStatementColumns<SalesAPI.ManagedStatement>(),
    {
      title: '操作',
      width: 150,
      render: (_, row) => {
        if (row.status === 'building') {
          return (
            <Button size="small" type="primary" onClick={() => askIssue(row.period)}>
              重新出单以补完
            </Button>
          );
        }
        return row.status === 'issued' ? (
          <Button size="small" onClick={() => setSettling(row)}>
            标记已结
          </Button>
        ) : null;
      },
    },
  ];

  const targetFor = (kind: Opened['kind']) => (opened?.kind === kind ? opened.target : null);
  const close = () => setOpened(null);

  return (
    <Space orientation="vertical" size={24} style={{ width: '100%' }}>
      <Space style={{ width: '100%', justifyContent: 'space-between' }} wrap>
        <Space wrap>
          <DatePicker picker="month" allowClear={false} value={month} onChange={setMonth} disabledDate={isUnfinishedMonth} aria-label="账期" />
          <Button type="primary" icon={<FileDoneOutlined />} disabled={!month} onClick={() => month && askIssue(month.format(PERIOD_FORMAT))}>
            出结算单
          </Button>
        </Space>
        <Button icon={<ReloadOutlined />} onClick={reload} loading={plugins.loading || statements.loading}>
          刷新
        </Button>
      </Space>

      {failures.length > 0 ? (
        <Alert
          type="error"
          showIcon
          closable={{ onClose: () => setFailures([]) }}
          title={`有 ${failures.length} 张结算单没出成`}
          description={
            <>
              <ul className="sales-failures">
                {failures.map((f) => (
                  <li key={`${f.pluginId}:${f.period}:${f.currency}`}>
                    <b>
                      {f.pluginId} · {f.period} · {f.currency}
                    </b>
                    :{f.error}
                  </li>
                ))}
              </ul>
              账行都还在,没有丢。按上面的原因处理好之后,再出一次同一个账期即可。
            </>
          }
        />
      ) : null}

      <div>
        <Space style={{ width: '100%', justifyContent: 'space-between', marginBottom: 12 }} wrap>
          <Typography.Title level={5} style={{ margin: 0 }}>
            参与分成的插件
          </Typography.Title>
          <Space wrap>
            <PluginPicker value={picked} onChange={setPicked} />
            <Button disabled={!picked} onClick={() => picked && setOpened({ kind: 'rates', target: picked })}>
              设比例
            </Button>
            <Button disabled={!picked} onClick={() => picked && setOpened({ kind: 'reporters', target: picked })}>
              上报密钥
            </Button>
          </Space>
        </Space>
        <Table<SalesAPI.ManagedPlugin>
          rowKey="pluginId"
          size="small"
          loading={plugins.loading}
          columns={pluginColumns}
          dataSource={plugins.data ?? []}
          scroll={{ x: 1100 }}
          pagination={{ pageSize: SALES_PAGE_SIZE, hideOnSinglePage: true }}
          locale={{ emptyText: <Empty description={plugins.error ? '插件没有读出来,请刷新重试' : '还没有插件参与分成。在右上角挑一个插件,先设比例,再登记上报密钥。'} /> }}
        />
      </div>

      <div>
        <Space style={{ width: '100%', justifyContent: 'space-between', marginBottom: 12 }} wrap>
          <Typography.Title level={5} style={{ margin: 0 }}>
            结算单
          </Typography.Title>
          <Space wrap>
            <DatePicker picker="month" placeholder="全部账期" onChange={(value) => statements.setFilters({ period: value?.format(PERIOD_FORMAT) })} />
            <Select
              allowClear
              placeholder="全部状态"
              style={{ width: 140 }}
              value={statements.filters.status}
              onChange={(status?: SalesAPI.StatementStatus) => statements.setFilters({ status })}
              options={Object.entries(STATEMENT_STATUS_TAG).map(([value, tag]) => ({ value: value as SalesAPI.StatementStatus, label: tag.text }))}
            />
          </Space>
        </Space>
        <Table<SalesAPI.ManagedStatement>
          rowKey="id"
          size="small"
          loading={statements.loading}
          columns={statementColumns}
          dataSource={statements.rows}
          rowClassName={salesStatementRowClass}
          scroll={{ x: 1250 }}
          locale={{ emptyText: <Empty description={statements.error ? '结算单没有读出来,请刷新重试' : '没有结算单'} /> }}
          expandable={{
            rowExpandable: (row) => row.status !== 'building',
            expandedRowRender: (row) => (
              <Space orientation="vertical" size={8} style={{ width: '100%' }}>
                <Typography.Text type="secondary">
                  建单 <span className="mono">{row.createdBySubject}</span>
                  {row.issuedBySubject ? (
                    <>
                      ,出完 <span className="mono">{row.issuedBySubject}</span>
                    </>
                  ) : null}
                  {row.settledBySubject ? (
                    <>
                      ,标已结 <span className="mono">{row.settledBySubject}</span>
                    </>
                  ) : null}
                </Typography.Text>
                {row.settleNote ? <Typography.Text type="secondary">结算备注:{row.settleNote}</Typography.Text> : null}
                <SalesStatementLines pluginId={row.pluginId} statement={row} />
              </Space>
            ),
          }}
          pagination={{ ...statements.pagination, showTotal: (n) => `共 ${n} 张结算单` }}
        />
      </div>

      <RatesModal target={targetFor('rates')} onClose={close} onChanged={reload} />
      <ReportersDrawer target={targetFor('reporters')} onClose={close} onChanged={reload} />
      <OrdersDrawer target={targetFor('orders')} onClose={close} onChanged={reload} />
      <SettleModal statement={settling} onClose={() => setSettling(null)} onChanged={reload} />
    </Space>
  );
}
