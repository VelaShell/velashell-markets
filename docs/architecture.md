# 架构与数据模型

## 分层

```
velashell-identity(独立仓库)  统一认证(OpenIddict + MongoDB):签令牌、账号与注册
        ╎ 只经 OIDC 协议往来:签名的 JWT + 一份 JWKS,没有任何代码依赖
        ╎ ——— 正因如此,它于 2026-08-30 拆了出去 ———
VelaShell.Market.Api            最小 API、OIDC 资源服务器、Markdown 渲染、审核台
        │
VelaShell.Market.Infrastructure Mongo 上下文与索引、S3 存储、ClamAV、检测流水线
        │
VelaShell.Market.Domain         实体与状态机(不依赖任何基础设施)
        │
VelaShell.PluginSdk             .vpx 容器与 plugin.json —— 与宿主同一份实现
```

认证服务与市场之间那条虚线是刻意的:两边**没有项目引用**,只共享一个 `sub` 字符串和
一份公钥。市场至今没有一行代码知道口令长什么样,认证服务也不知道插件是什么。
换掉任意一边(比如接企业既有的 IdP)只需要改配置里的 issuer。

## 集合

| 集合 | 主键 | 关键索引 |
| --- | --- | --- |
| `plugins` | **插件 id 本身** | `Tags`、`OwnerSubject`、`DisplayName+Summary+Id` 文本索引 |
| `plugin.versions` | ObjectId | **唯一** `PluginId+Version`、`Status+UploadedAt` |
| `plugin.reviews` | ObjectId | **唯一** `PluginId+Subject` |
| `sales.orders` | `{插件 id}:{订单号}` | `PluginId+CreatedAt`、`PluginId+Lines.StatementId` |
| `sales.rates` | `{插件 id}:{生效时刻的 unix 秒}` | 无 |
| `sales.reporters` | **公钥指纹**(kid) | `PluginId` |
| `sales.statements` | `{插件 id}:{账期 yyyy-MM}:{币种}` | `PluginId+Period`、`Status+Period` |

`sales.*` 四个只在销售分成启用时才会用到,见下面「销售分成」。

三条不变量刻意交给**唯一索引**而不是应用层"先查再写":并发下那种检查必然有窗口,
而一旦破了(同版本两份包、同一人多条评价、同 id 两个插件),数据没法自动修回来。

`plugins._id` 用插件 id 而不是 ObjectId,是因为插件 id 在 VelaShell 里本就全局唯一、
发布后不可改(它同时是命令前缀与插件私有数据的命名空间)—— 拿它当主键,
"同 id 重复上架"由数据库直接挡掉。

## 版本状态机

```
Quarantined ──检测──▶ Scanning ──┬─ 通过 ─────▶ Published ──撤回──▶ Withdrawn
     ▲                            ├─ 需复核 ──▶ Quarantined(等审核台)
     └──── 引擎故障重排队 ─────────┴─ 拒收 ────▶ Rejected
```

包(以及包里取出来的插件图标)在对象存储里的位置**由状态决定**:非 `Published` 一律在隔离桶。详见
[安全检测流水线](security-pipeline.md)。

## 评分

`Plugin.RatingAverage` / `RatingCount` 在每次评价增删改后**整体重算**,不做增量维护:
评价可改可删可隐藏,增量要处理的边界比一次聚合多得多,而这个量级下聚合的代价可以忽略。

## Markdown

只存原文,渲染在读取时做(`MarkdownRenderer`)。存 HTML 等于把一次转义失误永久固化进数据库,
而且以后想换渲染器都换不动。安全上两道:Markdig 关掉 HTML 直通,再对产物做白名单清洗
(`javascript:` / `data:` 之类的 scheme 与内联事件处理器)。

## 销售分成

插件作者自己收款,按比例欠平台佣金;商店只记账。对接与运维见 [sales.md](sales.md),这里只说数据怎么放。

```
plugins ─┬─ sales.reporters   上报公钥:谁有权替这个插件报账
         ├─ sales.rates       比例历史:只增不改
         ├─ sales.orders      一张订单一个文档,账行(销售、退款)内嵌在里面
         │       │ 账行的 StatementId
         │       ▼
         └─ sales.statements  结算单:building → issued → settled
```

- **四个集合都没有唯一索引,判重全靠 `_id`。** 主键由业务键拼成,重复上报、重复出单直接撞主键。
  kid 由公钥算出,所以一把公钥不可能登记给两个插件。
- **每次记账是一次单文档原子写**,不用多文档事务:销售与它的全部退款在同一个文档里,「累计退款不超过原价」
  一次带条件的更新就守住了。
- **账行只增不改。** 唯一会后补的是 `StatementId`(归哪张单),而且只补一次 —— 一行因此不可能进两张单。
- **出单先给账行盖章,再数盖了章的行。** 合计只在 `building` 时写一次;断在任何一步,重出一次就补完。
- **写要落稳才算数。** 这四个集合不跟随 Mongo 的默认值:副本集上写多数节点 + 日志(5 秒超时)、读多数;
  单机上写一个节点 + 日志(单机的「多数」不等日志落盘)。等不到就报 503,不应答成功。
- 记账时刻一律取商店时钟,不取上报方说的时间。

## 已实现的运维动作

- **保留期清扫**(`QuarantineJanitor`):被拒的包在隔离桶里留够保留期(默认 30 天)后删除对象,
  数据库记录与检测报告**保留** —— 作者仍然看得见当初为什么被拒,而占空间的二进制不必永远留着。
- **撤回版本**:拥有者或审核员可撤回已发布版本,**从正式桶物理删除**。只标状态的话,
  预签名 URL 的有效期内它仍然可下载,而撤回的典型原因(发错包、含敏感信息)恰恰不能接受"再放十分钟"。

## 尚未做的

- 插件源索引(供 VelaShell 宿主直接"浏览并安装"),即 VelaShell 蓝图 10 §3 的 registry;
- 下载统计的去重(当前每次签 URL 即 +1);
- 评价的举报与折叠、作者回复;
- 待人工复核的包没有超时策略与通知;
- 依赖成分分析与动态沙箱(见安全文档末尾)。
