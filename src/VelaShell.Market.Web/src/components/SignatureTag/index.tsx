import Chip from '@/components/Chip';
import { SIGNATURE_TAG } from '@/configs';
import { SafetyCertificateOutlined, StopOutlined, WarningOutlined } from '@ant-design/icons';
import { Tooltip } from 'antd';
import type { ReactNode } from 'react';

const ICONS: Record<string, ReactNode> = {
  Trusted: <SafetyCertificateOutlined />,
  Untrusted: <WarningOutlined />,
  Unsigned: <StopOutlined />,
  None: <StopOutlined />,
};

/** 签名状态的展示。未签名不是错误,但值得让人看见 —— 它决定了升级时能不能验身份连续性。 */
export default function SignatureTag({ state, icon = true }: { state?: MarketAPI.SignatureState; icon?: boolean }) {
  const key = state || 'Unsigned';
  // 认不得的状态一律按"未签名"展示,不把后端的枚举名原样露给用户。
  const preset = SIGNATURE_TAG[key] ?? SIGNATURE_TAG.Unsigned;
  const chip = (
    <Chip tone={preset.tone} icon={icon ? ICONS[key] : undefined}>
      {preset.text}
    </Chip>
  );
  return preset.tip ? <Tooltip title={preset.tip}>{chip}</Tooltip> : chip;
}
