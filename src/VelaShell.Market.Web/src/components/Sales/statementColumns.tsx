import Chip from '@/components/Chip';
import { STATEMENT_STATUS_TAG } from '@/configs';
import { formatDateTime } from '@/utils/format';
import { Space, Typography, type TableColumnsType } from 'antd';
import SalesAmount from './SalesAmount';

/**
 * 结算单表的公共列。归属人页与审核台各加各的列,金额怎么显示只写这一份。
 *
 * 没出完(building)的单合计都还是 0,但那不是真数 —— 一律显示破折号,不能显示成 0 元。
 */
export function salesStatementColumns<T extends SalesAPI.Statement>(): TableColumnsType<T> {
  const amount = (row: T, minor: number) => (row.status === 'building' ? '—' : <SalesAmount minor={minor} currency={row.currency} />);
  return [
    { title: '账期', dataIndex: 'period', width: 90, render: (value: string) => <span className="mono">{value}</span> },
    { title: '币种', dataIndex: 'currency', width: 70 },
    { title: '销售 / 退款', width: 100, align: 'right', render: (_, row) => (row.status === 'building' ? '—' : `${row.saleCount} / ${row.refundCount} 笔`) },
    { title: '销售额', width: 130, align: 'right', render: (_, row) => amount(row, row.grossMinor) },
    { title: '退款额', width: 130, align: 'right', render: (_, row) => amount(row, row.refundedMinor > 0 ? -row.refundedMinor : 0) },
    {
      title: '应付平台佣金',
      width: 190,
      align: 'right',
      render: (_, row) => (
        <Space size={8}>
          {row.status !== 'building' && row.commissionMinor < 0 ? (
            <Chip tone="danger" title="这个账期冲回的佣金多于新增的佣金">
              退款多于销售
            </Chip>
          ) : null}
          <b>{amount(row, row.commissionMinor)}</b>
        </Space>
      ),
    },
    {
      title: '状态',
      width: 190,
      render: (_, row) => {
        const tag = STATEMENT_STATUS_TAG[row.status];
        return (
          <Space orientation="vertical" size={2}>
            <Chip tone={tag.tone} title={tag.tip}>
              {tag.text}
            </Chip>
            {row.status !== 'building' ? (
              <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                {row.settledAt ? `${formatDateTime(row.settledAt)} 结清` : `${formatDateTime(row.issuedAt)} 出单`}
              </Typography.Text>
            ) : null}
            {row.paymentRef ? (
              <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                凭证号 <span className="mono">{row.paymentRef}</span>
              </Typography.Text>
            ) : null}
          </Space>
        );
      },
    },
  ];
}

/** 负数的结算单整行标出来:夹在一列正数里太容易被当成正常的一张处理掉。 */
export const salesStatementRowClass = (row: SalesAPI.Statement) => (row.status !== 'building' && row.commissionMinor < 0 ? 'sales-row-negative' : '');
