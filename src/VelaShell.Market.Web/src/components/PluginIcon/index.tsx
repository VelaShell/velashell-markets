import { PLUGIN_GRADIENTS } from '@/configs';
import { useState } from 'react';

/** 稳定散列:同一个 id 每次都落到同一块渐变上,列表刷新时图标不会跳色。 */
function hash(text: string): number {
  let value = 0;
  for (let i = 0; i < text.length; i += 1) {
    value = (value * 31 + text.charCodeAt(i)) | 0;
  }
  return Math.abs(value);
}

/**
 * 插件图标。包里带了 icon.png 的显示那张图;没带、或图片加载失败的,用插件 id 映射到一组渐变色块 ——
 * 比整墙灰色首字母更容易在列表里认出来。
 */
export default function PluginIcon({ id, name, iconUrl, size = 44 }: { id: string; name?: string; iconUrl?: string | null; size?: number }) {
  // 记的是「哪个地址失败了」而不是「失败过」:同一个组件换到另一个插件时,不该带着上一个的失败。
  const [failedUrl, setFailedUrl] = useState<string>();
  const borderRadius = Math.round(size / 4);
  if (iconUrl && iconUrl !== failedUrl) {
    // 名称总是紧挨着图标显示,alt 留空,免得读屏把同一个名字念两遍。
    return <img className="plugin-icon" src={iconUrl} alt="" width={size} height={size} loading="lazy" style={{ borderRadius }} onError={() => setFailedUrl(iconUrl)} />;
  }

  const initial = (name?.trim() || id).charAt(0).toUpperCase();
  return (
    <span
      className="plugin-icon"
      style={{
        width: size,
        height: size,
        fontSize: Math.round(size * 0.43),
        borderRadius,
        background: PLUGIN_GRADIENTS[hash(id) % PLUGIN_GRADIENTS.length],
      }}
    >
      {initial}
    </span>
  );
}
