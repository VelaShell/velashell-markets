# 销售分成

插件作者自己卖、自己收款,按约定的比例欠平台佣金。这个功能只管**记账**:作者的收款服务器把每一笔销售与退款
报给商店,商店按比例算佣金,每月出一张结算单,作者照单付给平台。

```
买家 ──付款──▶ 作者的收款服务器 ──签名上报──▶ 商店记账 ──每月──▶ 结算单 ──▶ 作者付给平台
```

- **钱不经过商店。** 商店不收款、不打款、不开票,也不替买家验证买没买过。
- **默认关闭。** 关着时除 `GET /api/me/sales/settings` 外一个端点都不挂,也不建索引。
- 商店只存订单号、金额、币种、时间、商品编号,**不收任何买家信息**(下面的契约会把多余的字段直接拒掉)。

配置项见 [deployment.md](deployment.md) 的「销售分成」一节,端点清单见 [api.md](api.md)。

## 一、启用

顺序不能乱:**先设比例,再登记公钥,最后让上报方开始报**。

1. **打开开关**:`.env` 里 `SALES_ENABLED=true`,再 `docker compose up -d api`(只 restart 不会重读 `.env`)。审核台多出「销售分成」页签。
2. **设比例**:在页签右上角挑插件,点「设比例」。不分成也要明确设成 0。
   一张订单用哪个比例在它入账那一刻就定死了,所以没有生效的比例时,下一步登记公钥会被拒(409);
   万一比例记录没了,上报也只会回 503 让对方重试,不会按 0 入账。
3. **登记公钥**:上报方生成密钥(做法见第三节),把**公钥** PEM 发给审核员,审核员点「上报密钥」登记。
   登记后显示的 kid 应当与上报方自己算的一致。私钥不要发给任何人。
4. **上报方启用**:填上商店地址、插件 id、私钥,开始上报。

每一步都不可逆或只增不改:比例设了不能改(只能再加一条更晚生效的,最远约到一年后),公钥吊销后不能恢复。

## 二、上报契约(v1)

```
POST /api/plugins/{pluginId}/sales/events
```

一次请求报一件事。不用登录,靠签名认人。

### 请求头

| 头 | 内容 |
| --- | --- |
| `X-Vela-Key-Id` | 公钥指纹 kid,16 位小写十六进制 |
| `X-Vela-Timestamp` | 签名时刻,unix 秒,十进制,无前导零。与商店时钟默认最多差 300 秒 |
| `X-Vela-Signature` | 签名,base64url,不带填充,恰好 86 个字符 |

三个头各恰好出现一次。

### 请求体

UTF-8 的 JSON,不带 BOM,最大 16 KiB。字段名区分大小写;**有不认识的字段、重复的字段、类型不对,一律 400**。

```json
{
  "eventId": "evt-0001",
  "type": "paid",
  "orderRef": "order-0001",
  "amountMinor": 19900,
  "currency": "CNY",
  "occurredAt": 1760000000,
  "sku": "pro-yearly"
}
```

| 字段 | 必填 | 规则 |
| --- | --- | --- |
| `eventId` | 是 | 1–64 个可见 ASCII 字符,不含空白与 `@`。只用来追查,**不是**判重的依据 |
| `type` | 是 | `paid`(销售)或 `refunded`(退款) |
| `orderRef` | 是 | 订单号。1–64 个字符,只能用字母、数字与 `.` `_` `-` |
| `refundRef` | 退款必填 | 退款编号,字符规则同上。`paid` 不许带 |
| `amountMinor` | 是 | 整数,最小货币单位(人民币就是分),1 到 10¹²。`paid` 填订单全额,`refunded` 填**这一次**退的数 |
| `currency` | 是 | 三位大写字母的 ISO 4217 代码。退款必须与订单相同 |
| `occurredAt` | 是 | 发生时间,unix **秒**。只用来展示,记账不看它 |
| `sku` | 否 | 商品编号,字符规则同 `orderRef`。只认销售那一次的 |

`orderRef` 与 `refundRef` 必须是不透明的编号,不要放邮箱、手机号、账号。

### 判重

- 一个 `orderRef` 只有一笔销售;同一张订单里,一个 `refundRef` 只有一笔退款。
- 原样重发不会记两次,回 200 `duplicate`,内容是**第一次**入账时的值。所以拿不准成没成,重发就对了。
- 编号相同而金额或币种不同,不会改写旧账,直接拒。**改单 = 退款 + 用新的订单号重报**。
- 一张订单可以退很多次,合计不超过订单全额。

### 应答

200:

```json
{
  "status": "recorded",
  "lineKey": "sale",
  "rateBps": 1000,
  "commissionMinor": 1990,
  "postedAt": "2026-03-01T08:00:00.123Z",
  "serverTime": "2026-03-01T08:00:00.1234567Z"
}
```

| 字段 | 含义 |
| --- | --- |
| `status` | `recorded` 这次记上了;`duplicate` 以前就记过 |
| `lineKey` | 账行的键:`sale` 或 `refund:{refundRef}` |
| `rateBps` | 这张订单的比例,万分之一。`1000` = 10%(仅为示例) |
| `commissionMinor` | 这一行的佣金,最小货币单位。退款是负数 |
| `postedAt` | 入账时刻(商店时钟,UTC)。比例与账期都按它算 |
| `serverTime` | 商店现在的时刻(UTC) |

失败:

```json
{ "error": "给人看的原因", "code": "sale_not_found", "retryable": true, "serverTime": "2026-03-01T08:00:00.1234567Z" }
```

### 返回码

**上报方只看状态码:400 / 409 / 413 / 422 放弃,200 完成,其余一律重试**(包括 5xx、超时、连不上)。
「放弃」是说原样重发永远不会成,要记下来让人看,不是悄悄丢掉。

| 状态码 | `code` | 做什么 | 原因 |
| --- | --- | --- | --- |
| 200 | `recorded` / `duplicate` | 完成 | |
| 400 | `bad_request` | **放弃** | 请求体不合契约 |
| 401 | `signature_invalid` | 重试 | 签名不对,或三个头缺失、重复、写法不对 |
| 401 | `key_unknown` | 重试 | 这把公钥没登记在这个插件名下 |
| 401 | `key_revoked` | 重试 | 公钥已吊销 |
| 401 | `timestamp_out_of_window` | 重试 | 时钟差太多,对照 `serverTime` |
| 404 | `plugin_not_found`,或没有 JSON 应答 | 重试 | 没有这个插件(或路径不对、商店没开这个功能) |
| 408 | `body_incomplete` | 重试 | 请求体没收全 |
| 409 | `amount_conflict` | **放弃** | 同一个编号已按别的金额或币种入账 |
| 409 | `order_voided` | **放弃** | 订单已被作废 |
| 413 | `body_too_large` | **放弃** | 请求体超过 16 KiB |
| 422 | `refund_exceeds_sale` | **放弃** | 累计退款会超过订单全额 |
| 422 | `currency_mismatch` | **放弃** | 退款币种与订单不同 |
| 424 | `sale_not_found` | 重试 | 退款先到了,它的销售还没报 |
| 429 | `rate_limited` | 重试 | 太频繁。等 `Retry-After` 秒 |
| 503 | `ledger_busy` | 重试 | 账本暂时不可用、同一张订单正被频繁改动,或这个插件没有生效的比例。**可能已经记上了**,重发会认出来 |

401 与 404 多半是配错了,等人修好自己就通,所以不放弃 —— 但一直不通要告警。

### 重试建议

- **先落库,再上报。** 收款成功时,在同一个数据库事务里把要报的内容写进一张待发表,由后台任务慢慢发。
  收款流程里直接调商店接口的话,商店一停你的收款也跟着停。
- 请求体在入队那一刻定下,重试时**一字不差地重发**;时间戳与签名则**每次现算**,否则第一次重试就会超出时间窗。
- 间隔从 1 分钟起翻倍,封顶几小时;不要按次数放弃。
- 请求超时不要短于 10 秒:商店等数据落稳时,一个 503 要约 5 秒才回得来。
- 同一张订单先报销售、成功后再报退款。
- 已经成功的记录留着。万一商店丢了账(见第五节),整批重发即可,已入账的不会重复。

## 三、签名怎么算

算法是 ECDSA P-256 + SHA-256。

**一次性:生成密钥。** 只把 `public.pem` 交给审核员。

```bash
openssl ecparam -name prime256v1 -genkey -noout -out private.pem
openssl ec -in private.pem -pubout -out public.pem

# kid:公钥(SPKI DER)的 SHA-256,取前 16 位小写十六进制
openssl pkey -pubin -in public.pem -outform DER | openssl dgst -sha256 -r | cut -c1-16
```

公钥只收 `openssl ec -pubout` 的默认写法(未压缩点、命名曲线)。

**每次上报(含重试):**

1. 定下请求体的字节 `body`。签的和发的必须是同一串,不要签完再让 HTTP 库重新序列化一遍。
2. 取当前 unix 秒 `timestamp`。
3. 拼签名串:下面五行用 `\n`(0x0A)连起来,**最后一行后面没有换行**,UTF-8。

   ```
   vela-sales-v1
   {pluginId}
   {kid}
   {timestamp}
   {body 的 SHA-256,小写十六进制}
   ```

   `{pluginId}` 与请求路径里的一字不差。URL 不进签名串。
4. 用私钥对签名串做 ECDSA(SHA-256),取**定长 64 字节的 `r||s`**(IEEE P1363)。
   很多库默认给的是 DER(第一个字节是 `0x30`、长度不定),商店不收:要么让库改出 P1363 格式,
   要么拆出 r 与 s,各自左补零到 32 字节再拼起来。
5. 做 base64url,去掉末尾的 `=`。

### 完整示例

bash + openssl,可以直接跑:

```bash
market=https://market.example.com
plugin_id=example.sample-plugin
body='{"eventId":"evt-0001","type":"paid","orderRef":"order-0001","amountMinor":19900,"currency":"CNY","occurredAt":1760000000,"sku":"pro-yearly"}'

kid=$(openssl pkey -in private.pem -pubout -outform DER | openssl dgst -sha256 -r | cut -c1-16)
timestamp=$(date +%s)
body_hash=$(printf '%s' "$body" | openssl dgst -sha256 -r | cut -c1-64)

# openssl 签出来的是 DER:取出两个整数,各补到 64 位十六进制,拼成 r||s,再转 base64url
signature=$(printf 'vela-sales-v1\n%s\n%s\n%s\n%s' "$plugin_id" "$kid" "$timestamp" "$body_hash" \
  | openssl dgst -sha256 -sign private.pem \
  | openssl asn1parse -inform DER \
  | grep -oE 'INTEGER +:[0-9A-F]+' | cut -d: -f2 \
  | awk '{ printf "%64s", $0 }' | tr ' ' '0' \
  | xxd -r -p | base64 | tr '+/' '-_' | tr -d '=\r\n')

curl -sS -X POST "$market/api/plugins/$plugin_id/sales/events" \
  -H 'Content-Type: application/json' \
  -H "X-Vela-Key-Id: $kid" \
  -H "X-Vela-Timestamp: $timestamp" \
  -H "X-Vela-Signature: $signature" \
  --data-binary "$body"
```

### 固定测试向量

写完自己的签名代码,拿这一组对一遍。这把钥只用于测试,私钥已销毁,**不要登记到任何商店**。

公钥:

```
-----BEGIN PUBLIC KEY-----
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEFoM+InJNqyGCmOI9IIawRlkzz958
dxTa9Ahhm7rnKtUtDiQ9boRQDBNmyyVNnCWSNSo8I9MKCcrCDdqnaQ+mcg==
-----END PUBLIC KEY-----
```

| 项 | 值 |
| --- | --- |
| kid | `ce3ab57e22f06b39` |
| pluginId | `example.sample-plugin` |
| timestamp | `1760000000` |
| body(一行,末尾无换行) | `{"eventId":"evt-0001","type":"paid","orderRef":"order-0001","amountMinor":19900,"currency":"CNY","occurredAt":1760000000,"sku":"pro-yearly"}` |
| body 的 SHA-256 | `bcdeac7f7fb13c0da361c0d5ea15cbb2a492be6a9d1c5306c21ef6e6dd7de484` |
| 签名 | `BiEa1Qu3gTc6KLjx1WhQsJ90olHrk4UPxLGr3nqvJeOfwLaSClpF85evl1Mx_raz9C-YpSOY6oLMJKw1iwU1IQ` |

签名串(换行写作 `\n`):

```
vela-sales-v1\nexample.sample-plugin\nce3ab57e22f06b39\n1760000000\nbcdeac7f7fb13c0da361c0d5ea15cbb2a492be6a9d1c5306c21ef6e6dd7de484
```

ECDSA 每次签出来的值都不一样,所以不要比签名本身。该比的是:**kid、body 的 SHA-256、签名串逐字相同**,
以及用上面的公钥能验过上面那枚签名。用 openssl 验(公钥存成 `vector.pem`):

```bash
vector=BiEa1Qu3gTc6KLjx1WhQsJ90olHrk4UPxLGr3nqvJeOfwLaSClpF85evl1Mx_raz9C-YpSOY6oLMJKw1iwU1IQ
hex=$(printf '%s==' "$vector" | tr '_-' '/+' | base64 -d | xxd -p | tr -d '\r\n')
printf 'asn1=SEQUENCE:s\n[s]\nr=INTEGER:0x%s\ns=INTEGER:0x%s\n' "${hex:0:64}" "${hex:64}" > vector.cnf
openssl asn1parse -genconf vector.cnf -noout -out vector.der

printf 'vela-sales-v1\nexample.sample-plugin\nce3ab57e22f06b39\n1760000000\nbcdeac7f7fb13c0da361c0d5ea15cbb2a492be6a9d1c5306c21ef6e6dd7de484' \
  | openssl dgst -sha256 -verify vector.pem -signature vector.der    # Verified OK
```

## 四、怎么记账

- **时刻以商店时钟为准。** 一笔账的入账时刻是商店收完这次请求的时刻,上报方说的 `occurredAt` 只用来看。
  所以报晚了,比例与账期都按晚的算。
- **比例是快照。** 订单入账时把当时生效的比例写进订单,之后改比例不影响它,也不影响它以后的退款。
- **取整。** 佣金 = 金额 × 比例,四舍五入到最小货币单位,全程整数。
- **退款冲回佣金。** 按累计算:这一笔冲回的 = 退后累计的佣金 − 退前累计的佣金。这样不管拆成几笔,退满时冲回的总和
  恰好等于当初的佣金。

  例(比例 10%,仅为示例):订单 1005,佣金 101。分三次各退 335,依次冲回 34、33、34,合计 101;
  若每笔单算,会冲回 34 × 3 = 102,多退一分。
- **账期是自然月**,月份在哪一刻切开由 `Sales:PeriodUtcOffsetHours` 定,默认按 UTC。
- **一张结算单收的是「账期结束之前入账、还没进过任何单」的全部账行**,不只是当月的。上个月没出单,这个月会一起收进来。
- **出过的单不再变。** 月结之后才来的退款,进下一期的单。
- **单子可以是负数。** 一期里冲回的佣金多于新增的,净额就是负的。商店照出负数,不自动结转到下期,怎么抵由双方线下定。
- 每个插件、每个账期、每个币种一张单,不做汇率换算。

商店里只有加账行,没有改账行。唯一能撤的是还没进结算单的订单:审核员可以**作废**(整张,不可恢复,原因会给插件作者看到)。

## 五、运维

### 每月出单

1. 审核台「销售分成」→ 选账期 →「出结算单」。一次把所有插件的都出了。
2. 看有没有「没出成」的,处理完原因再出一次同一个账期 —— 重复出单是安全的,只补没出完的。
3. 状态是「没出完」的单是中途断了,点「重新出单以补完」。
4. 作者在「我的插件」→「销售」里看到单子,付款给平台。
5. 平台**确认收到钱之后**点「标记已结」,填付款凭证号。不可撤销。
   负数的单反过来:是平台欠作者的,退还给作者、或抵扣进下一期之后再标。

账期结束后还要等 `Sales:CloseGraceMinutes`(默认 60 分钟)才许出单,早了回 409 `period_not_closed` 并告诉你最早什么时候。
这段时间留给「月末最后一刻收到、还没写完库」的上报,不能小于 5 分钟。

### 换钥

先登记新公钥(一个插件最多同时 4 把可用)→ 上报方换上新私钥 → 确认新钥的上报进来了 → 吊销旧的。
没发出去的上报会自动改用新钥,因为每次重试都现签。

### 私钥泄露

1. **立刻吊销。** 之后用它签的上报全部 401,真的那边会排队重试,不会丢。
2. 上报方换一把新钥,登记。
3. **在下次出单之前**查假账:订单列表里每条账行都带着签它的 kid 与入账时刻,与作者自己的收款记录逐笔对。
4. 假订单作废。真订单上混进了假退款的,只能整张作废,再用新的订单号重报。
5. 冒名者占用了某个真订单号的话,真的那条会收到 409 被放弃,同样要换个订单号重报。

已经进了结算单的不能作废,只能线下处理,所以先查账、后出单。

### 标已结时报 `statement_totals_mismatch`

标已结之前会把单子名下的账行重新数一遍,与单上的合计对不上就不让标。账行在系统里没有任何改动的途径,
出现它说明**有人直接改过库**。先别收款,三步:

1. **看两组数。** api 日志里搜「合计与账行对不上」,里面有单上的数与账行现在的数。账行那组是空的,说明有一行坏得读不出来。
2. **找出是哪一行。** 备份数据库,再列出这张单名下的账行,与作者的收款记录对:

   ```js
   // docker compose exec mongo_primary mongosh -u <用户> -p <口令> --authenticationDatabase admin velashell-market
   const id = "example.sample-plugin:2026-01:CNY";
   db.getCollection("sales.orders").aggregate([
     { $match: { "lines.statementId": id } },
     { $unwind: "$lines" },
     { $match: { "lines.statementId": id } },
     { $sort: { "lines.postedAt": 1 } },
     { $project: { _id: 1, key: "$lines.key", amount: "$lines.amountMinor", commission: "$lines.commissionMinor", postedAt: "$lines.postedAt" } }
   ]);
   ```

3. **改账行,不要改单上的合计。** 多出来的行,把它的 `statementId` 置空,它会自动进下一张单;
   少了的行(归属被人清掉了),把 `statementId` 写回这张单的编号;被改过的行,照实改回去。
   然后重新标已结。

   ```js
   db.getCollection("sales.orders").updateOne(
     { _id: "example.sample-plugin:order-0001" },
     { $set: { "lines.$[line].statementId": null } },
     { arrayFilters: [{ "line.key": "sale", "line.statementId": id }] });
   ```

出单时报「这张单名下有不合法的账行」,也是第 2、3 步。

### 数据库停了一个节点,上报全是 503

一笔账要等**多数节点都写进日志**才回 200。「主 + 从 + 仲裁」里存数据的只有两个,所以**从节点一停,上报就全部 503**,
每条约等 5 秒;审核台的写操作也一样。这是有意的:回了 200 上报方就不会再发,宁可停收,也不能应下一笔可能丢的账。
上报方会一直重试,从节点恢复后自己就通了,不会丢也不会记重。

### 断电,以及单机 Mongo

| | 200 意味着 | 哪种情况会丢 |
| --- | --- | --- |
| 副本集(compose 的默认) | 主、从都写进了日志 | 两个节点的盘同时出事 |
| 单机 | 这台机器写进了日志 | 这块盘出事 |

- 单机不受「从节点停了就停收」的影响,代价是账只有一份。
- **compose 那套副本集的三个节点在同一台机器上**,停电、坏盘会一起中招,这时并不比单机强多少。
- 进程被杀不会丢账。停电只要盘真的按要求落了盘也不会丢,但有的盘会谎报;要紧的话配 UPS。
- 无论哪种都要**备份**(账在 `sales.` 开头的四个集合里),并请上报方保留已报过的记录:真丢了就整批重发。
  重发的按重发那一刻入账,比例与账期可能与当初不同。
