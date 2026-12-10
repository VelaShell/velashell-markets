import { formatMinor } from '@/utils/format';

/** 一个金额。负数标红:账上的负数都意味着退款,混在一列正数里必须一眼挑得出来。 */
export default function SalesAmount({ minor, currency }: { minor: number; currency: string }) {
  return <span className={`sales-amount${minor < 0 ? ' sales-amount-negative' : ''}`}>{formatMinor(minor, currency)}</span>;
}
