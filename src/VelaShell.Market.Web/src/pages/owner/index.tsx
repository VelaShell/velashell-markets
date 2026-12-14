import { App, Button, Drawer, Empty, Form, Input, Skeleton, Space, Table, Tooltip, Typography } from 'antd';
import { EditOutlined, KeyOutlined, PayCircleOutlined, ReloadOutlined, SafetyCertificateOutlined } from '@ant-design/icons';
import { getApiKeySettings, getMyPlugins, getTrustedPublishingSettings, updatePlugin } from '@/services/me';
import { history, useRequest } from '@umijs/max';

import { Chip, PageShell } from '@/components';
import ApiKeysDrawer from './components/ApiKeysDrawer';
import SalesDrawer from './components/SalesDrawer';
import TrustedPublishersDrawer from './components/TrustedPublishersDrawer';
import { formatDateTime } from '@/utils/format';
import { keepResult } from '@/utils/request';
import { useSalesEnabled } from '@/hooks';
import { useState } from 'react';

/**
 * 我的插件:改页面文案与标签。
 *
 * 刻意**不能在这里改 id、版本、兼容信息** —— 那些一律取自包内的 plugin.json,
 * 让页面能改它们等于让展示与实际安装的东西对不上。
 */
export default function OwnerPage() {
  const { message } = App.useApp();
  const [form] = Form.useForm<MeAPI.PluginPatch>();
  const [editing, setEditing] = useState<MeAPI.MyPlugin | null>(null);

  const { data, loading, refresh } = useRequest(getMyPlugins, { formatResult: keepResult, onError: () => undefined });
  const items = data ?? [];

  // 商店没启用可信发布时整块不露 —— 给一个点进去只会 404 的入口不如不给。
  const { data: trustedSettings } = useRequest(getTrustedPublishingSettings, { formatResult: keepResult, onError: () => undefined });
  const trustedEnabled = !!trustedSettings?.enabled;
  // 存 id 而不是对象:登记 / 移除后列表刷新,抽屉要跟着拿到新的那份。
  const [trustedId, setTrustedId] = useState<string | null>(null);
  const trustedPlugin = items.find((p) => p.id === trustedId) ?? null;

  // 销售分成同理:商店没启用就没有按钮。
  const salesEnabled = useSalesEnabled();
  const [salesPlugin, setSalesPlugin] = useState<MeAPI.MyPlugin | null>(null);

  // API 密钥同理:商店没启用就不露入口。
  const { data: apiKeySettings } = useRequest(getApiKeySettings, { formatResult: keepResult, onError: () => undefined });
  const apiKeysEnabled = !!apiKeySettings?.enabled;
  const [apiKeysOpen, setApiKeysOpen] = useState(false);

  const { run: save, loading: saving } = useRequest((values: MeAPI.PluginPatch) => updatePlugin(editing!.id, values), {
    manual: true,
    onSuccess: () => {
      message.success('已保存');
      setEditing(null);
      refresh();
    },
    // 失败信息已由统一错误处理展示。
    onError: () => undefined,
  });

  const openEditor = (plugin: MeAPI.MyPlugin) => {
    setEditing(plugin);
    form.setFieldsValue({
      descriptionMarkdown: plugin.descriptionMarkdown,
      tags: plugin.tags?.join(', '),
      homepage: plugin.homepage,
    });
  };

  return (
    <PageShell
      title="我的插件"
      description="这里改的是插件页面的文案;id、版本与兼容信息取自包内的 plugin.json,改不了。"
      extra={
        <Space>
          {apiKeysEnabled && (
            <Button icon={<KeyOutlined />} onClick={() => setApiKeysOpen(true)}>
              API 密钥
            </Button>
          )}
          <Button icon={<ReloadOutlined />} onClick={refresh}>
            刷新
          </Button>
        </Space>
      }
    >
      {loading && !data ? (
        <Skeleton active paragraph={{ rows: 4 }} />
      ) : items.length === 0 ? (
        <Empty description="你还没有发布过插件" style={{ padding: '64px 0' }}>
          <Button type="primary" onClick={() => history.push('/upload')}>
            去发布
          </Button>
        </Empty>
      ) : (
        <Table<MeAPI.MyPlugin>
          rowKey="id"
          dataSource={items}
          loading={loading}
          pagination={false}
          scroll={{ x: 720 }}
          columns={[
            {
              title: '插件',
              render: (_, row) => (
                <Space orientation="vertical" size={0}>
                  <a onClick={() => history.push(`/plugins/${row.id}`)}>{row.displayName}</a>
                  <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                    {row.id}
                  </Typography.Text>
                </Space>
              ),
            },
            { title: '最新版本', dataIndex: 'latestVersion', width: 110, render: (value) => (value ? <span className="mono">v{value}</span> : <Chip>未发布</Chip>) },
            { title: '下载', dataIndex: 'downloads', width: 90 },
            { title: '评分', width: 120, render: (_, row) => (row.ratingCount > 0 ? `${row.ratingAverage.toFixed(1)} (${row.ratingCount})` : '—') },
            {
              title: '状态',
              width: 110,
              // 下架原因挂在标签上:作者最想知道的就是"为什么被下了"。
              render: (_, row) =>
                row.isUnlisted ? (
                  <Tooltip title={row.unlistedReason}>
                    <Chip tone="danger">已下架</Chip>
                  </Tooltip>
                ) : (
                  <Chip tone="ok">正常</Chip>
                ),
            },
            ...(trustedEnabled
              ? [
                  {
                    title: '可信发布',
                    width: 110,
                    render: (_: unknown, row: MeAPI.MyPlugin) =>
                      row.trustedPublishers?.length ? (
                        <Tooltip title={row.trustedPublishers.map((t) => `${t.repository} · ${t.workflow}${t.environment ? ` · ${t.environment}` : ''}`).join('\n')}>
                          <Chip tone="ok">{row.trustedPublishers.length} 条</Chip>
                        </Tooltip>
                      ) : (
                        <Chip>未登记</Chip>
                      ),
                  },
                ]
              : []),
            { title: '更新于', dataIndex: 'updatedAt', width: 180, render: formatDateTime },
            {
              title: '',
              width: (trustedEnabled ? 200 : 90) + (salesEnabled ? 90 : 0),
              render: (_, row) => (
                <Space size={0}>
                  <Button type="link" icon={<EditOutlined />} onClick={() => openEditor(row)}>
                    编辑
                  </Button>
                  {trustedEnabled && (
                    <Button type="link" icon={<SafetyCertificateOutlined />} onClick={() => setTrustedId(row.id)}>
                      可信发布
                    </Button>
                  )}
                  {salesEnabled && (
                    <Button type="link" icon={<PayCircleOutlined />} onClick={() => setSalesPlugin(row)}>
                      销售
                    </Button>
                  )}
                </Space>
              ),
            },
          ]}
        />
      )}

      <Drawer
        title={editing ? `编辑 ${editing.displayName}` : ''}
        size={640}
        open={!!editing}
        onClose={() => setEditing(null)}
        extra={
          <Button type="primary" loading={saving} onClick={() => form.submit()}>
            保存
          </Button>
        }
      >
        <Form form={form} layout="vertical" onFinish={save}>
          <Form.Item name="descriptionMarkdown" label="插件说明(Markdown)" extra="名称、版本与兼容信息取自包内的 plugin.json,不能在这里改。">
            <Input.TextArea rows={16} />
          </Form.Item>
          <Form.Item name="tags" label="标签" extra="逗号分隔,最多 10 个">
            <Input />
          </Form.Item>
          <Form.Item name="homepage" label="主页 / 仓库地址">
            <Input placeholder="https://github.com/…" />
          </Form.Item>
        </Form>
      </Drawer>

      {trustedSettings && <TrustedPublishersDrawer plugin={trustedPlugin} allPlugins={items} settings={trustedSettings} onClose={() => setTrustedId(null)} onChanged={refresh} />}

      <SalesDrawer plugin={salesPlugin} onClose={() => setSalesPlugin(null)} />

      {apiKeySettings && <ApiKeysDrawer open={apiKeysOpen} allPlugins={items} settings={apiKeySettings} onClose={() => setApiKeysOpen(false)} />}
    </PageShell>
  );
}
