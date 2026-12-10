import { Chip } from '@/components';
import { addReporter, getRates, getReporters, revokeReporter } from '@/services/sales';
import { formatBps, formatDateTime } from '@/utils/format';
import { keepResult } from '@/utils/request';
import { useRequest } from '@umijs/max';
import { Alert, App, Button, Drawer, Empty, Form, Input, Space, Table, Typography } from 'antd';
import { askReason } from '../askReason';
import type { SalesTarget } from './target';

/** 比例明确设成了 0% 时的提醒;约好了以后的比例也算,因为在那之前的订单照样是 0%。没设过的不归这里管,那种根本登记不了。 */
function zeroRateWarning(rates: SalesAPI.Rates): string | null {
  if (rates.currentRateBps !== 0) return null;
  const next = rates.items.filter((rate) => rate.state === 'upcoming').at(-1);
  return next
    ? `要到 ${formatDateTime(next.effectiveFrom)} 才按 ${formatBps(next.rateBps)} 计佣金,在那之前入账的订单都按 0% 记账,以后改不了。`
    : '之后的订单会按 0% 记账,以后改不了。要分成的话,请先设好比例,再登记密钥。';
}

/** 贴进来的是不是公钥。私钥在这里就拦下,不发出去。 */
function checkPublicKey(_: unknown, value?: string) {
  if (value?.includes('PRIVATE KEY')) return Promise.reject(new Error('这是私钥。私钥不能交给任何人,请贴对应的公钥'));
  if (!value?.includes('-----BEGIN PUBLIC KEY-----')) return Promise.reject(new Error('请贴 PEM 格式的公钥,以 -----BEGIN PUBLIC KEY----- 开头'));
  return Promise.resolve();
}

function Reporters({ target, onChanged }: { target: SalesTarget; onChanged: () => void }) {
  const api = App.useApp();
  const [form] = Form.useForm<SalesAPI.ReporterRequest>();
  const { data, loading, error, refresh } = useRequest(() => getReporters(target.id), { formatResult: keepResult, onError: () => undefined });
  const { data: rates } = useRequest(() => getRates(target.id), { formatResult: keepResult, onError: () => undefined });

  const { run: register, loading: registering } = useRequest((values: SalesAPI.ReporterRequest) => addReporter(target.id, values), {
    manual: true,
    formatResult: keepResult,
    onSuccess: (reporter: SalesAPI.Reporter) => {
      api.modal.success({
        title: '密钥已登记',
        okText: '知道了',
        content: (
          <>
            请与上报方核对指纹,一致才说明登记的是他们的公钥:
            <Typography.Text code copyable>
              {reporter.keyId}
            </Typography.Text>
          </>
        ),
      });
      form.resetFields();
      refresh();
      onChanged();
    },
    // 失败信息已由统一错误处理展示。列表照样刷新:服务端说「没能确认」时,其实可能已经登记上了。
    onError: () => {
      refresh();
      onChanged();
    },
  });

  // 登记前重读一次比例:抽屉可能开了很久,而按 0% 入的账改不回来。
  const { run: submit, loading: checking } = useRequest(async (values: SalesAPI.ReporterRequest) => ({ values, warning: zeroRateWarning(await getRates(target.id)) }), {
    manual: true,
    formatResult: keepResult,
    onSuccess: ({ values, warning }: { values: SalesAPI.ReporterRequest; warning: string | null }) => {
      if (!warning) {
        register(values);
        return;
      }
      api.modal.confirm({
        title: '现在的佣金比例是 0%',
        width: 520,
        content: <Alert type="error" showIcon title={warning} style={{ marginTop: 8 }} />,
        okText: '仍然登记',
        okButtonProps: { danger: true },
        cancelText: '先不登记',
        onOk: () => {
          register(values);
        },
      });
    },
    onError: () => undefined,
  });

  const revoke = (row: SalesAPI.Reporter) =>
    askReason(
      api,
      {
        title: `吊销密钥「${row.label}」`,
        danger: '不可撤销:吊销之后这把密钥不能恢复,也不能重新登记。',
        description: '从现在起用它签的上报一律被拒;已经入账的订单不受影响。正常换钥请先登记新的,再吊销旧的。',
        placeholder: '吊销原因(留作记录)',
        okText: '确认吊销',
      },
      async (reason) => {
        try {
          await revokeReporter(target.id, row.keyId, reason);
          api.message.success('密钥已吊销');
        } finally {
          // 没成也刷新:服务端说「没能确认」时,其实可能已经吊销了。
          refresh();
          onChanged();
        }
      },
    );

  const items = data?.items ?? [];
  const full = !!data && items.filter((row) => row.status === 'active').length >= data.maxActive;
  const warning = rates ? zeroRateWarning(rates) : null;
  // 没有生效的比例,服务端不让登记:那之后的订单会按 0 永久入账。
  const unset = !!rates && rates.currentRateBps === null;

  return (
    <Space orientation="vertical" size={20} style={{ width: '100%' }}>
      <Alert type="info" showIcon title="上报方用私钥给每一笔销售签名,商店用这里登记的公钥验签。私钥只留在上报方手里。" />
      {warning ? <Alert type="warning" showIcon title="现在的佣金比例是 0%" description={warning} /> : null}
      {unset ? <Alert type="warning" showIcon title="还没有生效的佣金比例" description="先设好比例才能登记密钥;不分成就明确设成 0。" /> : null}

      <Table<SalesAPI.Reporter>
        rowKey="keyId"
        size="small"
        loading={loading}
        pagination={false}
        dataSource={items}
        locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={error ? '密钥没有读出来,请关掉重开' : '还没有登记密钥'} /> }}
        columns={[
          {
            title: '密钥',
            render: (_, row) => (
              <Space orientation="vertical" size={0}>
                <span>{row.label}</span>
                <Typography.Text type="secondary" copyable className="mono" style={{ fontSize: 12 }}>
                  {row.keyId}
                </Typography.Text>
              </Space>
            ),
          },
          { title: '登记于', dataIndex: 'addedAt', width: 170, render: formatDateTime },
          {
            title: '状态',
            width: 220,
            render: (_, row) =>
              row.status === 'active' ? (
                <Chip tone="ok">可用</Chip>
              ) : (
                <Space orientation="vertical" size={2}>
                  <Chip tone="danger">已吊销</Chip>
                  <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                    {formatDateTime(row.revokedAt)}:{row.revokeReason}
                  </Typography.Text>
                </Space>
              ),
          },
          {
            title: '',
            width: 80,
            render: (_, row) =>
              row.status === 'active' ? (
                <Button size="small" danger onClick={() => revoke(row)}>
                  吊销
                </Button>
              ) : null,
          },
        ]}
      />

      <Form form={form} layout="vertical" onFinish={submit} requiredMark={false} disabled={full || unset}>
        <Typography.Title level={5} style={{ marginTop: 0 }}>
          登记新的密钥
        </Typography.Title>
        {full ? <Alert type="warning" showIcon title={`最多同时有 ${data.maxActive} 把可用的密钥,请先吊销不用的。`} style={{ marginBottom: 16 }} /> : null}
        <Form.Item name="label" label="名字" rules={[{ required: true, whitespace: true, message: '请填写名字' }]} extra="给人看的,用来分清是哪台服务器的密钥。">
          <Input maxLength={64} />
        </Form.Item>
        <Form.Item name="publicKeyPem" label="公钥(PEM)" rules={[{ validator: checkPublicKey }]}>
          <Input.TextArea rows={6} className="mono" placeholder={'-----BEGIN PUBLIC KEY-----\n…\n-----END PUBLIC KEY-----'} />
        </Form.Item>
        <Button type="primary" htmlType="submit" loading={checking || registering}>
          登记
        </Button>
      </Form>
    </Space>
  );
}

/** 一个插件的上报密钥:登记与吊销。 */
export default function ReportersDrawer({ target, onClose, onChanged }: { target: SalesTarget | null; onClose: () => void; onChanged: () => void }) {
  return (
    <Drawer title={target ? `上报密钥 · ${target.displayName}` : ''} size={760} open={!!target} onClose={onClose} destroyOnHidden>
      {target ? <Reporters key={target.id} target={target} onChanged={onChanged} /> : null}
    </Drawer>
  );
}
