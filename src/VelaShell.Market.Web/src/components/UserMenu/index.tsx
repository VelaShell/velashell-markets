import { accountCenterUrl, login, logout } from '@/utils/auth';
import { CloudUploadOutlined, DownOutlined, LogoutOutlined, ProfileOutlined, SafetyCertificateOutlined, UserOutlined } from '@ant-design/icons';
import { history, useModel } from '@umijs/max';
import { Avatar, Button, Dropdown, theme } from 'antd';

/**
 * 顶栏右侧的登录入口 / 用户菜单。
 *
 * 单独成组件而不是写在 app.tsx 的 `layout()` 里:那是个普通函数,用不了 hook,
 * 于是头像底色只能写死一个十六进制值 —— 换主色时改不到,暗色下也不跟着走。
 */
export default function UserMenu() {
  const { initialState } = useModel('@@initialState');
  const { token } = theme.useToken();
  const currentUser = initialState?.currentUser;

  if (!currentUser) {
    return (
      <Button type="primary" onClick={() => login()}>
        登录
      </Button>
    );
  }

  return (
    <Dropdown
      placement="bottomRight"
      menu={{
        items: [
          { key: 'mine', label: '我的上传', icon: <CloudUploadOutlined />, onClick: () => history.push('/mine') },
          { key: 'plugins', label: '我的插件', icon: <ProfileOutlined />, onClick: () => history.push('/owner') },
          { type: 'divider' as const },
          // 资料与口令归统一认证管,市场这边只给入口,不复刻一份表单。
          {
            key: 'account',
            label: (
              <a href={accountCenterUrl} target="_blank" rel="noreferrer noopener">
                账号与安全
              </a>
            ),
            icon: <SafetyCertificateOutlined />,
          },
          { key: 'logout', label: '退出登录', icon: <LogoutOutlined />, danger: true, onClick: () => logout() },
        ],
      }}
    >
      <span className="market-user-entry">
        <Avatar size={24} icon={<UserOutlined />} style={{ background: token.colorPrimary }} />
        <span className="market-user-name">{currentUser.name}</span>
        <DownOutlined className="market-user-caret" />
      </span>
    </Dropdown>
  );
}
