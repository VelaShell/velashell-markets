import { SalesAmount } from '@/components';
import { settleStatement } from '@/services/sales';
import { errorText, keepResult, maybeWritten } from '@/utils/request';
import { useRequest } from '@umijs/max';
import { Alert, App, Descriptions, Form, Input, Modal, Space } from 'antd';
import { useRef, useState } from 'react';

interface SettleModalProps {
  /** 要标记的结算单;为 null 时弹窗关闭。 */
  statement: SalesAPI.ManagedStatement | null;
  onClose: () => void;
  /** 标成了,或者没标成但那张单可能已经变了:刷新列表。 */
  onChanged: () => void;
}

/** 标记一张结算单已结:开发者已经把这笔佣金付给平台(负数的单反过来,是平台欠开发者)。失败原因留在弹窗里:其中一种是「账对不上,先别收」,一闪而过会误事。 */
export default function SettleModal({ statement, onClose, onChanged }: SettleModalProps) {
  const { message } = App.useApp();
  const [form] = Form.useForm<SalesAPI.SettleRequest>();
  const [failure, setFailure] = useState<{ title: string; text: string } | null>(null);
  // 校验是异步的,光靠按钮转圈挡不住抢在它转起来之前的第二下。
  const submitting = useRef(false);

  const { run: settle, loading } = useRequest((values: SalesAPI.SettleRequest) => settleStatement(statement!.id, { paymentRef: values.paymentRef.trim(), note: values.note?.trim() || undefined }), {
    manual: true,
    formatResult: keepResult,
    onSuccess: () => {
      submitting.current = false;
      message.success('已标记为已结');
      onChanged();
      onClose();
    },
    onError: (error: unknown) => {
      submitting.current = false;
      setFailure({ title: maybeWritten(error) ? '不确定标记上没有' : '没有标记成功', text: errorText(error) });
      onChanged();
    },
  });

  const submit = (values: SalesAPI.SettleRequest) => {
    if (submitting.current) return;
    submitting.current = true;
    settle(values);
  };

  // 负数 = 这一期冲回的佣金多于新增的,钱是反着走的。
  const owedByPlatform = !!statement && statement.commissionMinor < 0;

  return (
    <Modal
      title="标记结算单已结"
      open={!!statement}
      onCancel={onClose}
      onOk={() => {
        setFailure(null);
        form.submit();
      }}
      okText="确认已结"
      okButtonProps={{ danger: true, loading }}
      cancelText="取消"
      width={560}
      destroyOnHidden
      afterClose={() => {
        setFailure(null);
        form.resetFields();
      }}
    >
      {statement ? (
        <Space orientation="vertical" size={16} style={{ width: '100%' }}>
          <Alert
            type="error"
            showIcon
            title={`${owedByPlatform ? '确认平台已经把这笔钱退还给开发者、或已抵扣进下一期,再标记。' : '确认平台已经收到开发者付的这笔佣金再标记。'}不可撤销:标记之后改不回来,凭证号也不能再改。`}
          />
          {owedByPlatform ? <Alert type="warning" showIcon title="这张单是负数:退款冲回的佣金多于新增的佣金,是平台欠开发者,不用开发者付款。" /> : null}
          <Descriptions
            column={1}
            size="small"
            bordered
            items={[
              { key: 'plugin', label: '插件', children: statement.pluginId },
              { key: 'owner', label: '归属人', children: statement.ownerName ?? statement.ownerSubject },
              { key: 'period', label: '账期', children: statement.period },
              {
                key: 'amount',
                label: owedByPlatform ? '平台欠开发者' : '应付平台佣金',
                children: (
                  <b>
                    <SalesAmount minor={Math.abs(statement.commissionMinor)} currency={statement.currency} />
                  </b>
                ),
              },
            ]}
          />
          <Form form={form} layout="vertical" onFinish={submit} requiredMark={false}>
            <Form.Item
              name="paymentRef"
              label={owedByPlatform ? '退还或抵扣的凭证号' : '付款凭证号'}
              extra={`${owedByPlatform ? '平台退还或抵扣这笔钱的凭证号。' : '开发者付款的凭证号。'}插件归属人看得到,用来对账。`}
              rules={[
                { required: true, whitespace: true, message: '请填写凭证号' },
                { pattern: /^\P{Cc}*$/u, message: '不能有换行等控制字符' },
              ]}
            >
              {/* 表单里只有这一个单行框,浏览器会把回车当成提交 —— 不可撤销的事不能这么点下去,只认「确认已结」按钮。 */}
              <Input maxLength={128} onKeyDown={(event) => event.key === 'Enter' && event.preventDefault()} />
            </Form.Item>
            <Form.Item name="note" label="备注" extra="只有审核员看得到。">
              <Input.TextArea rows={2} maxLength={500} showCount />
            </Form.Item>
          </Form>
          {failure ? <Alert type="error" showIcon title={failure.title} description={failure.text} /> : null}
        </Space>
      ) : null}
    </Modal>
  );
}
