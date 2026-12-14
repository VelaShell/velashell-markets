import { request } from '@umijs/max';

/** 当前用户画像(名字 + 是否审核员)。未登录/失效时抛错,由调用方决定怎么兜。 */
export async function getProfile() {
  return request<MeAPI.Profile>('/api/me', { method: 'GET', skipErrorHandler: true });
}

/** 我发布的插件。 */
export async function getMyPlugins() {
  return request<MeAPI.MyPlugin[]>('/api/me/plugins', { method: 'GET' });
}

/** 更新我的插件页面(说明/标签/主页)。id、版本、兼容信息取自包内 plugin.json,不可改。 */
export async function updatePlugin(id: string, data: MeAPI.PluginPatch) {
  return request(`/api/plugins/${id}`, { method: 'PUT', data });
}

/** 商店是否启用了可信发布,以及 CI 要用的 audience。 */
export async function getTrustedPublishingSettings() {
  return request<MeAPI.TrustedPublishingSettings>('/api/me/trusted-publishing', { method: 'GET' });
}

/** 给一个或多个自己的插件登记可信发布者。 */
export async function addTrustedPublisher(data: MeAPI.TrustedPublisherRequest) {
  return request<MeAPI.TrustedPublisherResult>('/api/me/trusted-publishers', { method: 'POST', data });
}

/** 移除一条可信发布者。 */
export async function removeTrustedPublisher(pluginId: string, publisherId: string) {
  return request(`/api/plugins/${pluginId}/trusted-publishers/${publisherId}`, { method: 'DELETE' });
}

/** 商店是否启用了 API 密钥及有效期、数量上限配置。 */
export async function getApiKeySettings() {
  return request<MeAPI.ApiKeySettings>('/api/me/api-keys/settings', { method: 'GET' });
}

/** 列出我生成过的 API 密钥(最新在前,不含明文与哈希)。 */
export async function listApiKeys() {
  return request<MeAPI.ApiKey[]>('/api/me/api-keys', { method: 'GET' });
}

/** 生成一把新的 API 密钥。明文只在本次响应里出现一次。 */
export async function createApiKey(data: MeAPI.ApiKeyCreateRequest) {
  return request<MeAPI.ApiKeyCreated>('/api/me/api-keys', { method: 'POST', data });
}

/** 吊销自己的一把 API 密钥(不可恢复)。 */
export async function revokeApiKey(keyId: string) {
  return request(`/api/me/api-keys/${encodeURIComponent(keyId)}`, { method: 'DELETE' });
}
