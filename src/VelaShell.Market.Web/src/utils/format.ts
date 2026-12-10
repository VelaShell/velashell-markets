/** 展示层的格式化。这些函数原先散在四个页面里各写一遍,口径还不完全一致。 */

/** 包大小。1MB 以下按 KB 显示,再小也至少写 1 KB —— "0 KB"看起来像上传失败。 */
export function formatSize(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '—';
  if (bytes >= 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
  return `${Math.max(1, Math.round(bytes / 1024))} KB`;
}

/** 日期时间。空值统一显示破折号,免得页面上出现 "Invalid Date"。 */
export function formatDateTime(value?: string | null): string {
  if (!value) return '—';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? '—' : date.toLocaleString();
}

/** 只到日的日期。 */
export function formatDate(value?: string | null): string {
  if (!value) return '—';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? '—' : date.toLocaleDateString();
}

/** 评分摘要:没人评过就说"暂无评价",不要显示 "0 / 5"(那看起来像被打了满堂差评)。 */
export function formatRating(average: number, count: number): string {
  return count > 0 ? `${average.toFixed(1)} · ${count} 条` : '暂无评价';
}

/**
 * 相对时间:「3 天前」。
 *
 * 列表与卡片上用它而不是绝对日期 —— 读者关心的是"这东西还在维护吗",
 * 而 "2026-08-24" 要在脑子里减一次才回答得了这个问题。超过一个月就回到绝对日期:
 * 「7 个月前」这种说法既不精确,也不比日期本身更好读。
 */
export function formatRelative(value?: string | null): string {
  if (!value) return '—';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return '—';
  const minutes = Math.floor((Date.now() - date.getTime()) / 60000);
  if (minutes < 1) return '刚刚';
  if (minutes < 60) return `${minutes} 分钟前`;
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return `${hours} 小时前`;
  const days = Math.floor(hours / 24);
  if (days < 30) return `${days} 天前`;
  return date.toLocaleDateString();
}

/** 大数字加千位分隔符。下载量到四位数以后不分隔就很难一眼读出量级。 */
export function formatCount(value?: number | null): string {
  return typeof value === 'number' && Number.isFinite(value) ? value.toLocaleString() : '—';
}

/**
 * 紧凑数字:41200 → 41.2k。首屏那三个大数字用它 ——
 * 那里要的是量级,写全反而把三个数字的宽度拉得参差不齐。
 */
export function formatCompact(value?: number | null): string {
  if (typeof value !== 'number' || !Number.isFinite(value)) return '—';
  if (value < 1000) return String(value);
  if (value < 1000000) return `${(value / 1000).toFixed(value < 10000 ? 1 : 0)}k`;
  return `${(value / 1000000).toFixed(1)}M`;
}

/**
 * 最小货币单位的整数 → 给人看的金额。
 *
 * 一个主单位等于多少最小单位由币种说了算(有的没有小数,有的是三位),所以问 Intl,不写死 100。
 * 小数点是在数字串上点出来的,不做除法:钱不能经过浮点。
 */
export function formatMinor(minor: number, currency: string): string {
  const formatter = new Intl.NumberFormat('zh-CN', { style: 'currency', currency });
  const fraction = formatter.resolvedOptions().maximumFractionDigits ?? 2;
  const digits = String(Math.abs(minor)).padStart(fraction + 1, '0');
  const point = digits.length - fraction;
  const decimal = fraction > 0 ? `${digits.slice(0, point)}.${digits.slice(point)}` : digits;
  return formatter.format(`${minor < 0 ? '-' : ''}${decimal}` as Intl.StringNumericLiteral);
}

/** 万分之一 → 百分比:1000 → 10%,1250 → 12.5%。 */
export function formatBps(bps: number): string {
  const whole = Math.trunc(bps / 100);
  const fraction = String(bps % 100)
    .padStart(2, '0')
    .replace(/0+$/, '');
  return fraction ? `${whole}.${fraction}%` : `${whole}%`;
}

/** 分成比例。没设过显示「未设」—— 显示成 0% 会让人以为说好了不分成。 */
export function formatRate(bps: number | null): string {
  return bps === null ? '未设' : formatBps(bps);
}

/**
 * 百分比文字 → 万分之一:「12.5」→ 1250。不在 0–100 之间或多于两位小数时返回 null。
 *
 * 按字符拆开算,不乘 100:浮点里 0.29 * 100 是 28.999999999999996。
 */
export function percentToBps(text: string): number | null {
  const match = /^(\d{1,3})(?:\.(\d{1,2}))?$/.exec(text.trim());
  if (!match) return null;
  const bps = Number(match[1]) * 100 + Number((match[2] ?? '').padEnd(2, '0'));
  return bps <= 10000 ? bps : null;
}
