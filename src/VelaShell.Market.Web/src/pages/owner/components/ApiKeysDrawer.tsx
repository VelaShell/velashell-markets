import { DeleteOutlined, KeyOutlined } from '@ant-design/icons';
import { useRequest } from '@umijs/max';
import { Alert, App, Button, Checkbox, Drawer, Empty, Form, Input, Modal, Popconfirm, Select, Space, Table, Tooltip, Typography } from 'antd';
import { useEffect, useMemo, useState } from 'react';

import { Chip } from '@/components';
import { createApiKey, listApiKeys, revokeApiKey } from '@/services/me';
import { formatDateTime } from '@/utils/format';
import { keepResult } from '@/utils/request';

interface ApiKeysDrawerProps {
  open: boolean;
  /** 我名下的全部插件,用于范围候选与实时匹配计数。 */
  allPlugins: MeAPI.MyPlugin[];
  settings: MeAPI.ApiKeySettings;
  onClose: () => void;
}

type FormValues = {
  name: string;
  patterns: string[];
  permissions: MeAPI.ApiKeyPermission[];
  expiresInDays: number;
};

const PRESET_LIFETIMES = [30, 90, 180, 365];

const PERMISSION_LABELS: Record<MeAPI.ApiKeyPermission, string> = {
  read: '只读',
  push: '推送',
  withdraw: '撤回',
};

/** 与后端 ApiKeyPatterns.Matches 对齐的范围匹配,用于生成表单下方实时提示命中数。 */
function matchesPattern(rawPattern: string, pluginId: string): boolean {
  const pattern = rawPattern.trim().toLowerCase();
  if (!pattern || !pluginId) return false;
  if (pattern === '*') return true;
  if (pattern.endsWith('.*')) {
    const prefixWithDot = pattern.slice(0, -1);
    return prefixWithDot.length > 1 && pluginId.length > prefixWithDot.length && pluginId.startsWith(prefixWithDot);
  }
  return pattern === pluginId;
}

function cliSnippet(key: string) {
  const origin = window.location.origin;
  return [`export VELA_PLUGIN_API_KEY='${key}'`, `vela-plugin push ./dist/acme.demo-1.0.0.vpx --source ${origin} --wait`].join('\n');
}

function curlSnippet(key: string, uploadPath: string) {
  const origin = window.location.origin;
  return [`export VELA_PLUGIN_API_KEY='${key}'`, `curl -sS --fail-with-body -H "Authorization: Bearer $VELA_PLUGIN_API_KEY" \\`, `  -F "file=@./dist/acme.demo-1.0.0.vpx" ${origin}${uploadPath}`].join(
    '\n',
  );
}

function renderState(row: MeAPI.ApiKey) {
  if (row.state === 'active') {
    return <Chip tone="ok">有效</Chip>;
  }
  if (row.state === 'expired') {
    return <Chip tone="warn">已过期</Chip>;
  }
  const chip = <Chip tone="danger">已吊销</Chip>;
  return row.revokeReason ? <Tooltip title={`吊销原因：${row.revokeReason}`}>{chip}</Tooltip> : chip;
}

/**
 * API 密钥管理抽屉:列出、生成、吊销密钥,并在生成成功时仅显示一次明文。
 * 明文仅存在于组件内存状态中,关闭弹窗或抽屉立即清空,绝不写入任何本地存储。
 */
export default function ApiKeysDrawer({ open, allPlugins, settings, onClose }: ApiKeysDrawerProps) {
  const { message } = App.useApp();
  const [form] = Form.useForm<FormValues>();
  const [createdKey, setCreatedKey] = useState<MeAPI.ApiKeyCreated | null>(null);
  const selectedPatterns = Form.useWatch('patterns', form);

  const lifetimeOptions = useMemo(() => {
    const candidates = new Set<number>(PRESET_LIFETIMES.filter((d) => d <= settings.maxLifetimeDays));
    if (settings.defaultLifetimeDays >= 1 && settings.defaultLifetimeDays <= settings.maxLifetimeDays) {
      candidates.add(settings.defaultLifetimeDays);
    }
    return [...candidates].sort((a, b) => a - b).map((days) => ({ value: days, label: `${days} 天` }));
  }, [settings.maxLifetimeDays, settings.defaultLifetimeDays]);

  const patternOptions = useMemo(() => [{ value: '*', label: '全部我的插件（*）' }, ...allPlugins.map((p) => ({ value: p.id, label: `${p.displayName}（${p.id}）` }))], [allPlugins]);

  const matchedCount = useMemo(() => {
    const patterns = selectedPatterns ?? [];
    if (patterns.length === 0) return 0;
    return allPlugins.filter((p) => patterns.some((pat) => matchesPattern(pat, p.id))).length;
  }, [allPlugins, selectedPatterns]);

  const {
    data: keys,
    loading: loadingKeys,
    run: fetchKeys,
  } = useRequest(listApiKeys, {
    manual: true,
    formatResult: keepResult,
    onError: () => undefined,
  });

  const { run: create, loading: creating } = useRequest(
    (values: FormValues) =>
      createApiKey({
        name: values.name,
        patterns: values.patterns,
        permissions: values.permissions,
        expiresInDays: values.expiresInDays,
      }),
    {
      manual: true,
      formatResult: keepResult,
      onSuccess: (created: MeAPI.ApiKeyCreated) => {
        setCreatedKey(created);
        form.resetFields(['name', 'patterns']);
        form.setFieldsValue({ permissions: ['push'], expiresInDays: settings.defaultLifetimeDays });
        fetchKeys();
      },
      onError: () => undefined,
    },
  );

  const { run: revoke } = useRequest((keyId: string) => revokeApiKey(keyId), {
    manual: true,
    formatResult: keepResult,
    onSuccess: () => {
      message.success('已吊销');
      fetchKeys();
    },
    onError: () => undefined,
  });

  useEffect(() => {
    if (open) {
      form.resetFields();
      form.setFieldsValue({
        patterns: [],
        permissions: ['push'],
        expiresInDays: settings.defaultLifetimeDays,
      });
      fetchKeys();
    } else {
      setCreatedKey(null);
    }
  }, [open, form, settings.defaultLifetimeDays, fetchKeys]);

  const handleCloseDrawer = () => {
    setCreatedKey(null);
    onClose();
  };

  return (
    <>
      <Drawer title="API 密钥" size={860} open={open} onClose={handleCloseDrawer} destroyOnHidden>
        <Space orientation="vertical" size={20} style={{ width: '100%' }}>
          <Alert
            type="info"
            showIcon
            title="供命令行、CI 与脚本自动发布已有插件的新版本"
            description={
              <>
                API 密钥等同于你对匹配插件的发布权限，请像密码一样作为机密保管，绝不要提交进代码仓库。 如果使用 GitHub Actions，建议优先使用免存机密的<b>可信发布</b>。
                <br />
                密钥明文<b>只在生成成功时显示一次</b>，关闭后无法再次查看。请将发布用 API 密钥与包签名私钥分开保管， 以免单点泄露同时失去发布与签名两道防线。
              </>
            }
          />

          <Table<MeAPI.ApiKey>
            rowKey="id"
            size="small"
            loading={loadingKeys}
            pagination={false}
            scroll={{ x: 760 }}
            dataSource={keys ?? []}
            locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="还没有生成过 API 密钥" /> }}
            columns={[
              { title: '名称', dataIndex: 'name', width: 130 },
              { title: 'keyId', dataIndex: 'id', width: 120, render: (value: string) => <span className="mono">{value}</span> },
              {
                title: '范围',
                dataIndex: 'patterns',
                render: (patterns: string[]) => (
                  <Space size={4} wrap>
                    {patterns.map((p) => (
                      <span key={p} className="mono">
                        {p}
                      </span>
                    ))}
                  </Space>
                ),
              },
              {
                title: '权限',
                dataIndex: 'permissions',
                width: 120,
                render: (perms: MeAPI.ApiKeyPermission[]) => perms.map((p) => PERMISSION_LABELS[p] ?? p).join(' / '),
              },
              { title: '状态', width: 90, render: (_, row) => renderState(row) },
              { title: '到期', dataIndex: 'expiresAt', width: 150, render: formatDateTime },
              {
                title: '最后使用',
                width: 190,
                render: (_, row) =>
                  row.lastUsedAt ? (
                    <Space orientation="vertical" size={0}>
                      <span>{formatDateTime(row.lastUsedAt)}</span>
                      {row.lastUsedAddress && (
                        <Typography.Text type="secondary" className="mono" style={{ fontSize: 12 }}>
                          {row.lastUsedAddress}
                        </Typography.Text>
                      )}
                      {row.lastUsedAgent && (
                        <Typography.Text type="secondary" ellipsis={{ tooltip: row.lastUsedAgent }} style={{ fontSize: 12, maxWidth: 170 }}>
                          {row.lastUsedAgent}
                        </Typography.Text>
                      )}
                    </Space>
                  ) : (
                    <Typography.Text type="secondary">从未使用</Typography.Text>
                  ),
              },
              {
                title: '',
                width: 60,
                render: (_, row) =>
                  row.state === 'active' ? (
                    <Popconfirm title="吊销后这把密钥会立即失效且不可恢复。" okText="吊销" okButtonProps={{ danger: true }} onConfirm={() => revoke(row.id)}>
                      <Button type="text" danger icon={<DeleteOutlined />} aria-label="吊销" />
                    </Popconfirm>
                  ) : null,
              },
            ]}
          />

          <Form form={form} layout="vertical" onFinish={create} requiredMark={false}>
            <Typography.Title level={5} style={{ marginTop: 0 }}>
              生成新密钥
            </Typography.Title>
            <Form.Item name="name" label="名称" rules={[{ required: true, message: '请填写密钥名称' }]} extra="用于区分用途（如 GitLab CI、发布脚本），1–64 字符。">
              <Input maxLength={64} placeholder="release-ci" prefix={<KeyOutlined />} />
            </Form.Item>
            <Form.Item
              name="patterns"
              label="插件范围"
              rules={[{ required: true, message: '请至少选择或输入一条插件范围' }]}
              extra={
                <Space orientation="vertical" size={2}>
                  <span>可选择名下插件、选「全部我的插件（*）」，或手输前缀通配（如 acme.*）。仅对你名下已存在的插件生效，不能认领新 id。</span>
                  <Typography.Text type={matchedCount === 0 ? 'warning' : 'secondary'}>
                    当前匹配到你名下 {matchedCount} 个插件{matchedCount === 0 ? ' —— 这把密钥现在推不了任何插件' : ''}
                  </Typography.Text>
                </Space>
              }
            >
              <Select mode="tags" allowClear tokenSeparators={[',', ' ']} options={patternOptions} placeholder="选择插件或输入 acme.*" />
            </Form.Item>
            <Form.Item name="permissions" label="权限" rules={[{ required: true, message: '请至少选择一种权限' }]} extra="push 与 withdraw 均隐含只读权限；CI 一般只需勾选推送。">
              <Checkbox.Group>
                <Space orientation="vertical" size={6}>
                  <Checkbox value="read">只读（read）—— 查询密钥信息、插件与版本检测报告</Checkbox>
                  <Checkbox value="push">推送（push）—— 给范围内已有插件上传新版本</Checkbox>
                  <Checkbox value="withdraw">
                    撤回（withdraw）—— <Typography.Text type="warning">可以把已发布版本从商店删除，CI 一般不需要</Typography.Text>
                  </Checkbox>
                </Space>
              </Checkbox.Group>
            </Form.Item>
            <Form.Item name="expiresInDays" label="有效期" rules={[{ required: true, message: '请选择有效期' }]} extra={`最长 ${settings.maxLifetimeDays} 天，不支持永不过期的密钥。`}>
              <Select options={lifetimeOptions} style={{ width: 200 }} />
            </Form.Item>
            <Button type="primary" htmlType="submit" loading={creating}>
              生成密钥
            </Button>
          </Form>
        </Space>
      </Drawer>

      <Modal
        title="请立即保存你的 API 密钥"
        open={!!createdKey}
        onCancel={() => setCreatedKey(null)}
        onOk={() => setCreatedKey(null)}
        okText="我已保存，关闭"
        cancelButtonProps={{ style: { display: 'none' } }}
        maskClosable={false}
        width={680}
        destroyOnHidden
      >
        {createdKey && (
          <Space orientation="vertical" size={16} style={{ width: '100%' }}>
            <Alert type="warning" showIcon title="明文只显示这一次" description="关闭本窗口后商店不会再展示这串密钥。如遗失请直接吊销并重新生成。" />
            <div style={{ padding: '10px 12px', borderRadius: 6, background: 'var(--surface-alt)', border: '1px solid var(--hairline)' }}>
              <Typography.Paragraph copyable={{ text: createdKey.key }} className="mono" style={{ marginBottom: 0, wordBreak: 'break-all' }}>
                {createdKey.key}
              </Typography.Paragraph>
            </div>
            <div>
              <Typography.Title level={5} style={{ marginTop: 0 }}>
                方式一：使用 vela-plugin CLI（推荐）
              </Typography.Title>
              <div className="markdown-body">
                <Typography.Paragraph copyable={{ text: cliSnippet(createdKey.key) }} style={{ marginBottom: 0 }}>
                  <pre>
                    <code>{cliSnippet(createdKey.key)}</code>
                  </pre>
                </Typography.Paragraph>
              </div>
            </div>
            <div>
              <Typography.Title level={5} style={{ marginTop: 0 }}>
                方式二：使用 curl 直接上传
              </Typography.Title>
              <div className="markdown-body">
                <Typography.Paragraph copyable={{ text: curlSnippet(createdKey.key, settings.uploadPath) }} style={{ marginBottom: 0 }}>
                  <pre>
                    <code>{curlSnippet(createdKey.key, settings.uploadPath)}</code>
                  </pre>
                </Typography.Paragraph>
              </div>
            </div>
          </Space>
        )}
      </Modal>
    </>
  );
}
