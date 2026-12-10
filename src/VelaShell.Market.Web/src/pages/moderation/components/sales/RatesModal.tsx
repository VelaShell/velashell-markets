import { Chip } from '@/components';
import { SALES_RATE_STATE_TAG } from '@/configs';
import { addRate, getRates } from '@/services/sales';
import { formatBps, formatDateTime, percentToBps } from '@/utils/format';
import { keepResult } from '@/utils/request';
import { useRequest } from '@umijs/max';
import { Alert, App, Button, DatePicker, Empty, Form, Input, Modal, Space, Table, Typography } from 'antd';
import dayjs, { type Dayjs } from 'dayjs';
import type { SalesTarget } from './target';

type FormValues = { percent: string; effectiveFrom?: Dayjs | null; note?: string };

function RatesForm({ target, onChanged }: { target: SalesTarget; onChanged: () => void }) {
  const { message, modal } = App.useApp();
  const [form] = Form.useForm<FormValues>();
  const { data, loading, error, refresh } = useRequest(() => getRates(target.id), { formatResult: keepResult, onError: () => undefined });

  // 填的是百分比,记的是万分之一;校验不过就走不到这里,所以一定换算得出来。
  const submit = ({ percent, effectiveFrom, note }: FormValues) => {
    const rateBps = percentToBps(percent)!;
    const upcoming = (data?.items ?? []).filter((rate) => rate.state === 'upcoming').length;
    modal.confirm({
      title: `把 ${target.displayName} 的佣金比例设为 ${formatBps(rateBps)}`,
      width: 520,
      content: (
        <Space orientation="vertical" size={12} style={{ width: '100%', marginTop: 8 }}>
          <Alert type="error" showIcon title="设了就不能改、也不能撤销,只能再加一条更晚生效的。" />
          <Typography.Text>
            <b>{effectiveFrom ? formatDateTime(effectiveFrom.toISOString()) : '现在'}</b> 起入账的新订单按 <b>{formatBps(rateBps)}</b> 计佣金;已经入账的订单和它们的退款不受影响。
          </Typography.Text>
          {upcoming > 0 ? <Typography.Text type="warning">已约好还没生效的 {upcoming} 条仍会按各自的时间生效。</Typography.Text> : null}
        </Space>
      ),
      okText: '确认设置',
      okButtonProps: { danger: true },
      cancelText: '取消',
      onOk: async () => {
        try {
          await addRate(target.id, { rateBps, effectiveFrom: effectiveFrom?.unix(), note: note?.trim() || undefined });
          message.success('比例已设置');
          form.resetFields();
        } finally {
          // 没成也刷新:服务端说「没能确认」时,其实可能已经设上了。
          refresh();
          onChanged();
        }
      },
    });
  };

  return (
    <Space orientation="vertical" size={20} style={{ width: '100%' }}>
      <Table<SalesAPI.Rate>
        rowKey="effectiveFrom"
        size="small"
        loading={loading}
        dataSource={data?.items ?? []}
        pagination={{ pageSize: 5, hideOnSinglePage: true }}
        locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={error ? '比例没有读出来,请关掉重开' : '还没设过比例。设了才能登记上报密钥;不分成就设成 0'} /> }}
        columns={[
          { title: '比例', width: 80, render: (_, row) => <b>{formatBps(row.rateBps)}</b> },
          { title: '生效于', dataIndex: 'effectiveFrom', width: 170, render: formatDateTime },
          {
            title: '',
            width: 90,
            render: (_, row) => <Chip tone={SALES_RATE_STATE_TAG[row.state].tone}>{SALES_RATE_STATE_TAG[row.state].text}</Chip>,
          },
          { title: '备注', dataIndex: 'note', render: (value) => value || '—' },
        ]}
      />
      <Form form={form} layout="vertical" onFinish={submit} requiredMark={false}>
        <Form.Item
          name="percent"
          label="新的佣金比例"
          extra="0 到 100,最多两位小数。"
          rules={[
            {
              validator: (_, value?: string) => (percentToBps(value ?? '') === null ? Promise.reject(new Error('请填 0 到 100 之间的数,最多两位小数')) : Promise.resolve()),
            },
          ]}
        >
          <Input inputMode="decimal" suffix="%" style={{ width: 200 }} />
        </Form.Item>
        <Form.Item
          name="effectiveFrom"
          label="从什么时候起"
          extra="不填就是立即。只能往后约,最多一年,不能追溯。"
          rules={[
            {
              validator: (_, value?: Dayjs | null) => {
                if (value && !value.isAfter(dayjs())) return Promise.reject(new Error('要晚于现在'));
                if (value?.isAfter(dayjs().add(1, 'year'))) return Promise.reject(new Error('最多约到一年后'));
                return Promise.resolve();
              },
            },
          ]}
        >
          <DatePicker showTime placeholder="立即" disabledDate={(date) => date.isBefore(dayjs(), 'day') || date.isAfter(dayjs().add(1, 'year'), 'day')} style={{ width: 240 }} />
        </Form.Item>
        <Form.Item name="note" label="备注">
          <Input maxLength={500} />
        </Form.Item>
        <Button type="primary" htmlType="submit">
          设比例
        </Button>
      </Form>
    </Space>
  );
}

/** 设佣金比例:历史在上,新的一条在下。 */
export default function RatesModal({ target, onClose, onChanged }: { target: SalesTarget | null; onClose: () => void; onChanged: () => void }) {
  return (
    <Modal title={target ? `佣金比例 · ${target.displayName}` : ''} open={!!target} onCancel={onClose} footer={null} width={640} destroyOnHidden>
      {target ? <RatesForm key={target.id} target={target} onChanged={onChanged} /> : null}
    </Modal>
  );
}
