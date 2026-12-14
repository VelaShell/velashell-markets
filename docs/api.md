# API 一览

匿名可读、登录可写、审核台另需名单。完整定义在开发环境的 `/swagger`。

需登录的接口要在请求头带 `Authorization: Bearer <access_token>`,令牌由统一认证服务签发
(授权码 + PKCE,见 [identity-integration.md](identity-integration.md))。协议端点本身
(`/connect/authorize`、`/connect/token`、`/connect/userinfo`、`/connect/endsession`)
在认证服务上,不在这个 API 里。面向自动化发布的 `/api/publish/*` 端点只认 API 密钥
(`Authorization: Bearer vela_…`),与用户令牌及 GitHub OIDC 令牌互不通用(互相 401)。

## 公开(无需登录)

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/stats` | 站点概览:`plugins` / `versions` / `downloads` / `blockingPublished` |
| GET | `/api/plugins` | 检索。`q` 关键词、`tag` 标签、`apiLevel` 宿主兼容性、`featured` 只看编辑推荐、`installedIds` 已安装插件 ID 列表(可选)、`sort`(updated/downloads/rating/created)、`page`/`size` |
| GET | `/api/plugins/{id}` | 详情:渲染后的 Markdown、已发布版本列表、每个版本的贡献点与**公开检测结论** |
| GET | `/api/plugins/latest` | **按 id 批量取最新已发布版本**(宿主插件管理页检查更新用)。`ids` 逗号分隔(≤200)、`pre` 是否把预发布也算进来(默认否)。返回按插件 id 索引的表:版本号、`apiLevel` / `minHostVersion` / `minSdkVersion`、签名结论与**发布者指纹**、两个 SHA-256、包大小。已下架的插件与商店上没有的 id **不出现在结果里**,与详情接口 404 的口径一致 |
| GET | `/api/plugins/{id}/related` | 相关插件:`byAuthor`(同一作者)+ `byTags`(标签重合) |
| GET | `/api/plugins/{id}/icons/{sha256}.png` | 插件图标(PNG)。地址不用自己拼,取应答里的 `iconUrl`;只有已发布版本的图标取得到 |
| GET | `/api/plugins/{id}/versions/{version}/download` | 换一个短时效下载 URL(**只签正式桶**),同时返回两个 SHA-256 |
| GET | `/api/plugins/tags` | 标签云 |
| GET | `/api/plugins/{id}/reviews` | 评价列表(分页)。`sort`:`recent`(默认)/ `lowest` / `highest` |
| GET | `/health` | 健康检查 |

`GET /api/plugins?installedIds=acme.redis&installedIds=acme.ssh` 从符合其他检索条件的公开插件中排除这两个 ID。每个 ID 各传一个 `installedIds` 查询参数,不用逗号拼接。省略参数或所有值均为空白时按原目录检索。`total` 是分页前的匹配数,`items` 按原有排序分页。检查更新仍用 `/api/plugins/latest` 的 `ids` 参数。

## 需登录

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/me` | 当前用户,含 `subject` / `email` / `isModerator` |
| GET | `/api/me/plugins` | 我拥有的插件 |
| POST | `/api/uploads/inspect` | **只读预检**:读出包内清单与签名状态,不落盘、不入库、不排队。顺带回答"这个 id 是不是已被别人认领""这个版本是不是已发布",以及包里的 `icon.png` 为什么用不上(`iconProblem`,没有图标或图标合格时为 `null`)。清单不合法(含版本号不合 `SemanticVersion`,见下)时 400 |
| POST | `/api/uploads` | 上传 `.vpx`(multipart:`file` + `description` / `releaseNotes` / `tags`)。**同步只做认领与落隔离桶**,检测在后台。清单不合法(含版本号不合 `SemanticVersion`)时 400,不占隔离区 |
| POST | `/api/uploads/preview` | 把 Markdown 渲染成插件页上最终会显示的 HTML(与发布走同一个渲染器) |
| GET | `/api/uploads/mine` | 我的上传与完整检测报告 |
| PUT | `/api/plugins/{id}` | 改插件页面(描述 / 标签 / 主页)。仅拥有者 |
| POST | `/api/plugins/{id}/versions/{version}/withdraw` | 撤回版本(**从正式桶物理删除**)。拥有者或审核员 |
| GET | `/api/plugins/{id}/reviews/mine` | 我对该插件的评价(没有则 204) |
| PUT | `/api/plugins/{id}/reviews` | 发表或修改我的评价(每人每插件一条) |
| DELETE | `/api/plugins/{id}/reviews` | 删除我的评价 |
| PUT | `/api/plugins/{id}/reviews/{reviewId}/reply` | 作者公开回复一条评价,`{ "body": "…" }`。仅拥有者 |
| DELETE | `/api/plugins/{id}/reviews/{reviewId}/reply` | 撤下作者回复。仅拥有者 |
| GET | `/api/me/trusted-publishing` | 商店的可信发布设置:`enabled` / `audience` / `uploadPath`。「我的插件」页据此决定露不露登记入口 |
| POST | `/api/me/trusted-publishers` | 给自己的一个或多个插件登记可信发布者,`{ "pluginIds": [...], "repository": "owner/repo", "workflow": "release.yml", "environment": "market" }`(`environment` 可选)。商店向 GitHub 查出仓库的数字 id 存下;返回 `added` / `skipped`(重复或已达上限)。未启用可信发布时 404 |
| DELETE | `/api/plugins/{id}/trusted-publishers/{publisherId}` | 移除一条可信发布者。仅拥有者 |
| GET | `/api/me/sales/settings` | 商店有没有开销售分成:`{ "enabled": … }`。没开时也在,「我的插件」页据此决定露不露「销售」入口 |
| GET | `/api/me/api-keys/settings` | 商店有没有开 API 密钥:`{ "enabled", "maxLifetimeDays", "defaultLifetimeDays", "maxActiveKeys", "uploadPath" }`。没开时也在,「我的插件」页据此决定露不露「API 密钥」入口 |
| GET | `/api/me/api-keys` | 列出我生成过的 API 密钥(最新在前,最多 200 条,含最后使用时间/来源/User-Agent 与状态,不含明文与哈希)。仅 `ApiKeys:Enabled=true` 时挂载 |
| POST | `/api/me/api-keys` | 生成一把新的 API 密钥,`{ "name", "patterns": [...], "permissions": [...], "expiresInDays"? }`。返回 `201 Created`(带 `Cache-Control: no-store`),明文 `key` 只在这一次出现。达有效上限回 409 `too_many_keys`。仅启用时挂载 |
| DELETE | `/api/me/api-keys/{keyId}` | 吊销自己的一把 API 密钥(不可恢复,幂等 204)。不存在或不是自己的均回 404。仅启用时挂载 |

下面四个只在 `Sales:Enabled=true` 时才挂载,**仅拥有者或审核员**(否则 403;没有这个插件 404):

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/plugins/{pluginId}/sales/summary` | 销售概览:`rateBps` 现在的比例(**没设过是 `null`**,与设成 0 是两回事)、`nextRate` 约好还没生效的下一条、`activeKeyIds` 可用公钥的指纹、`open` 还没进结算单的合计、`payable` 已出未付的结算单合计。后两个都按币种分开 |
| GET | `/api/plugins/{pluginId}/sales/orders` | 订单与账行,新的在前。`open`:`true` 只看还有账行没进结算单的,`false` 只看其余的(全进了单,或已作废),不填都看;`page`/`size` |
| GET | `/api/plugins/{pluginId}/sales/statements` | 结算单列表,账期近的在前;`page`/`size` |
| GET | `/api/plugins/{pluginId}/sales/statements/{statementId}` | 一张结算单与它收的账行(账行分页,`page`/`size`)。别的插件的单 404 |

## 可信发布(GitHub Actions OIDC 令牌,`GitHubOidc:Enabled=true` 时才挂载)

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| POST | `/api/uploads/trusted` | CI 上传已有插件的新版本(multipart:`file` + 可选 `releaseNotes`)。请求头带 GitHub Actions 签发的 OIDC 令牌,`aud` 须为 `GitHubOidc:Audience`。插件不存在 404(首个版本须登录手动上传),没有匹配的可信发布者 403,版本已发布 409,其余与 `/api/uploads` 相同:`202 Accepted` 进隔离区 |

匹配规则与安全边界见 [security-pipeline.md](security-pipeline.md) 的「可信发布」一节。CI 里申请令牌:

```bash
token=$(curl -sSf -H "Authorization: Bearer $ACTIONS_ID_TOKEN_REQUEST_TOKEN" \
  "$ACTIONS_ID_TOKEN_REQUEST_URL&audience=velashell-market" | jq -r .value)
curl -sS --fail-with-body -H "Authorization: Bearer $token" -F "file=@my.plugin-1.2.0.vpx" \
  https://market.example.com/api/uploads/trusted
```

工作流需要 `permissions: id-token: write`。

## API 密钥(`ApiKeys:Enabled=true` 时才挂载)

请求头一律带 `Authorization: Bearer vela_…`(只认 `Bearer`,不设 `X-Api-Key`),限流超限时返回 `429 { "error", "code": "rate_limited" }` 并附 `Retry-After`(秒)。

| 方法 | 路径 | 所需权限 | 说明 |
| --- | --- | --- | --- |
| GET | `/api/publish/whoami` | `read` | 查看当前密钥的 `keyId`、`name`、`patterns`、`permissions`、`expiresAt` |
| GET | `/api/publish/plugins` | `read` | 列出归密钥所有者所有且命中范围的插件(`id`、`displayName`、`latestVersion`、`isUnlisted`、`updatedAt`,按 `updatedAt` 倒序) |
| GET | `/api/publish/plugins/{id}/versions` | `read` | 列出指定插件全部状态的版本(最多 200 条,按 `uploadedAt` 倒序,含 `status` / `state` / `final` / `publishedVia`,不含检测发现) |
| GET | `/api/publish/plugins/{id}/versions/{version}` | `read` | 查看单个版本的检测状态(`state` / `final`)、校验和、签名与完整 `scan.findings` |
| POST | `/api/publish/uploads` | `push` | 上传已有插件的新版本(multipart:`file` + 可选 `releaseNotes`,不读 `description` / `tags`)。与手动上传共用隔离与检测链:`202 Accepted` 进隔离区,已发布回 `409`,包不合法回 `400` |
| POST | `/api/publish/plugins/{id}/versions/{version}/withdraw` | `withdraw` | 撤回指定已发布版本(从正式桶物理删除并回退插件最新版本,成功 `204`,非已发布版本回 `404`) |

常见错误码(`{ "error", "code" }`):

| HTTP | `code` | 含义 |
| --- | --- | --- |
| 401 | `invalid_key` | 缺少凭据、格式/校验位不对、密钥不存在或哈希不匹配 |
| 401 | `key_expired` | 密钥已过期 |
| 401 | `key_revoked` | 密钥已被吊销 |
| 403 | `missing_permission` | 密钥缺少该端点所需权限(`push` 与 `withdraw` 隐含 `read`) |
| 403 | `out_of_scope` | 插件 id 不在密钥的 `patterns` 范围内 |
| 404 | `plugin_not_found` | 插件不存在或归属他人(两种情况返回相同应答体) |
| 404 | `version_not_found` | 指定插件下没有这个版本 |
| 429 | `rate_limited` | 触发每分钟请求或每小时推送限流(见 `Retry-After`) |

示例(上传并查询检测状态):

```bash
curl -sS --fail-with-body \
  -H "Authorization: Bearer $VELA_PLUGIN_API_KEY" \
  -F "file=@acme.snippets-1.2.0.vpx" \
  -F "releaseNotes=Bug fixes" \
  https://market.example.com/api/publish/uploads

curl -sS --fail-with-body \
  -H "Authorization: Bearer $VELA_PLUGIN_API_KEY" \
  https://market.example.com/api/publish/plugins/acme.snippets/versions/1.2.0
```

## 销售上报(`Sales:Enabled=true` 时才挂载)

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| POST | `/api/plugins/{pluginId}/sales/events` | 作者的收款服务器上报一次销售或退款。不用登录,靠 `X-Vela-Key-Id` / `X-Vela-Timestamp` / `X-Vela-Signature` 三个头里的签名认人。请求体最大 16 KiB,按插件 + 来源地址 + 公钥限流(超出 429,带 `Retry-After`) |

请求体、签名算法、返回码与重试规则见 [sales.md](sales.md)。

## 审核员(`Auth:ModeratorSubjects`)

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/moderation/queue` | 待人工复核的版本(带完整检测报告、上传者与该插件的历史发布数) |
| GET | `/api/moderation/versions/{id}/entries` | 包内清单(文件名 / 大小 / 可疑标记)。**只对仍在隔离区的版本开放** |
| GET | `/api/moderation/versions/{id}/sample` | 下载隔离区里的样本包。**由 API 转发字节流**,不签发对外 URL |
| POST | `/api/moderation/versions/{id}/approve` | 放行并发布(与自动放行走同一条 `PublishAsync`)。`{ "reason": "…" }` 可选,填了会记进报告。版本号不合现行规则(规则收紧之前进隔离区的)时 409,只能驳回 |
| POST | `/api/moderation/versions/{id}/reject` | 驳回,`{ "reason": "…" }` 必填 |
| GET | `/api/moderation/plugins` | 插件治理列表(含已下架) |
| POST | `/api/moderation/plugins/{pluginId}/unlist` | 软下架,`{ "reason": "…" }` |
| POST | `/api/moderation/plugins/{pluginId}/relist` | 恢复上架 |
| POST | `/api/moderation/plugins/{pluginId}/takedown` | 强制下架(物理删除正式桶里的包),`{ "reason": "…" }` |
| POST | `/api/moderation/plugins/{pluginId}/clear-description` | 清空违规描述,`{ "reason": "…" }` |
| POST | `/api/moderation/plugins/{pluginId}/feature` | 设为「编辑推荐」(浏览页首屏那张双宽卡片) |
| POST | `/api/moderation/plugins/{pluginId}/unfeature` | 取消编辑推荐 |
| GET | `/api/moderation/reviews` | 评价治理列表(含已隐藏) |
| POST | `/api/moderation/reviews/{id}/hide` / `unhide` / `purge` | 隐藏 / 取消隐藏 / 彻底删除,`hide` 与 `purge` 要 `{ "reason": "…" }` |
| POST | `/api/moderation/api-keys/{keyId}/revoke` | 按 `keyId` 吊销任意用户的 API 密钥,`{ "reason": "…" }` 必填(所有者在密钥列表中可见),不可恢复。仅 `ApiKeys:Enabled=true` 时挂载 |

销售分成的审核台(`Sales:Enabled=true` 时才挂载):

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/moderation/sales/plugins` | 登记过公钥或设过比例的插件一览:比例(没设过是 `null`)、公钥数、还没进结算单的合计。不分页 |
| GET | `/api/moderation/sales/plugins/{pluginId}/reporters` | 上报公钥(含已吊销):`maxActive` 与 `items`。只给指纹,不给公钥原文 |
| POST | `/api/moderation/sales/plugins/{pluginId}/reporters` | 登记一把公钥,`{ "label": "…", "publicKeyPem": "…" }`。还没有生效的比例、已登记过、可用的满 4 把时 409 |
| POST | `/api/moderation/sales/plugins/{pluginId}/reporters/{keyId}/revoke` | 吊销一把公钥,`{ "reason": "…" }` 必填。不可恢复 |
| GET | `/api/moderation/sales/plugins/{pluginId}/rates` | 比例历史,生效晚的在前。`currentRateBps` 没有生效的时是 `null` |
| POST | `/api/moderation/sales/plugins/{pluginId}/rates` | 新增一条比例,`{ "rateBps": 0–10000, "effectiveFrom": unix 秒, "note": "…" }`。`rateBps` 是万分之一;`effectiveFrom` 不填就是立即,填了要晚于现在、不超过一年。只增不改 |
| POST | `/api/moderation/sales/plugins/{pluginId}/orders/void` | 作废一张还没进结算单的订单,`{ "orderRef": "…", "reason": "…" }` 都必填。不可恢复;原因插件作者看得到。已作废或已进单 409 |
| POST | `/api/moderation/sales/statements` | 给一个过完的账期出结算单,`{ "period": "yyyy-MM" }`,一次出全部插件的。可重入。返回 `period` / `completed`(这次出完的)/ `failures`(没出成的与原因)/ `statements`(这个账期现有的全部)。没到时候 409 `period_not_closed`,`notBefore` 是最早可出的时刻 |
| GET | `/api/moderation/sales/statements` | 结算单列表,可按 `period`、`status`(`building` / `issued` / `settled`)筛;`page`/`size` |
| POST | `/api/moderation/sales/statements/{id}/settle` | 标记已收到款,`{ "paymentRef": "…", "note": "…" }`,`paymentRef` 必填。不可撤销。没有这张单 404 `statement_not_found`;409:`statement_not_issued` 还没出完、`statement_already_settled` 已标过、`statement_totals_mismatch` 合计与账行对不上(处理办法见 [sales.md](sales.md)) |

## 几个刻意的约定

- **销售金额一律是最小货币单位的整数**(字段后缀 `Minor`,人民币就是分),比例一律是万分之一(`rateBps`),没有小数。
- 需登录的销售端点(`settings` 除外)在数据库不可用时回 **503 `ledger_busy`**,而不是 500。写操作遇到它表示**不确定写没写进去**:
  刷新看一眼,没生效再做一次。重做是安全的,已经生效的会被拒。
- **插件 id、版本、apiLevel、minHostVersion、hostMode 一律取自包内的 `plugin.json`**,任何接口都不接受手填 —— 否则展示的和实际装的能对不上。
- **版本号的规则与先后一律以 SDK 的 `SemanticVersion` 为准**(与宿主、`vela-plugin` 同一份实现)。
  上传时 `version` / `minHostVersion` / `minSdkVersion` 都要能被它解析(比 SDK 清单正则严:`1.0.0-beta.01`、
  `1.0.0-a..b` 这类会被拒,报错里给出改法)。详情页的版本列表、`LatestVersion` 与 `/api/plugins/latest`
  按完整 SemVer 优先级排序(`beta.2 < beta.10`);规则收紧之前就已发布、如今解析不出的版本排在最旧,
  只要还有合法版本就不会被挑成「最新」。「正式版」指能解析且不带预发布后缀的版本。
- 上传是 `202 Accepted` 而不是 `201`:那一刻包只是进了隔离区,还不是"已发布"。可信发布同理。
- 下载每次签 URL 即 `$inc` 计数(原子),目前**不做去重**。
- 评价的 Markdown 与插件描述一样,**只存原文**,渲染在读取时做并经白名单清洗。
- 详情页上的检测结论是**删过的**:只给判定、起止时间与引擎版本,**不下发 findings 原文** ——
  那些带包内路径的诊断信息只给上传者(`/api/uploads/mine`)和审核员(`/api/moderation/queue`)。
  公开出去等于把"这个包哪里值得注意"整理成一份现成的清单挂在详情页上。
- 插件列表、详情、相关插件,以及「我的插件」与审核台的插件治理列表都带 `iconUrl`:**站内相对路径**(拼在商店地址后面),
  没有图标时为 `null`。路径里带内容哈希,换了图地址就变,可以放心缓存。图标从哪来、怎么算合格见
  [security-pipeline.md](security-pipeline.md) 的「插件图标」。
- 隔离桶**永远不签发对外可访问的 URL**。审核员看样本走 `/sample`,每次读取都带自己的令牌,
  过期即失效,也留得下日志。`PackageStorage.CreateDownloadUrl` 刻意只认正式桶,没有隔离桶的重载。
- 「编辑推荐」是人工开关,不按下载量自动算:自动榜单只会把已经很火的插件推得更火,
  而首屏那个位置的价值恰恰在于能顶起一个没人知道的好插件。
- `contributes` 是清单里的**声明式贡献点**(命令、协议、工作台),不是权限清单 ——
  VelaShell 的清单格式目前没有能力/权限声明字段,界面上不要把它说成"该插件申请的权限"。
- **API 密钥不能认领新插件 id**:与可信发布同一立场,每个插件的首个版本仍须登录商店手动上传,之后才能用 API 密钥推送新版本。
- **`plugin_not_found` 不区分「不存在」与「归属他人」**:`/api/publish/*` 遇到未上架的 id 与已由别人认领的 id 时返回完全一致的 404 应答体,避免被拿来探测他人插件。
