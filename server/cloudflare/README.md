# 众包训练数据接收服务（Cloudflare Workers + D1）

HAM 点名助手的**可选**后端：接收客户端上传的已确认训练样本、审核、撤回、统计。
契约以 `.git/opencode-team/20261220-1602-hamtrain/training-data-contracts/01-architect-contracts.md`
（§4 上传 API / §5 状态机 / §6 隐私）为准，本目录只是它的服务端实现。

- 运行时：Cloudflare Workers（零依赖，只用 `fetch` / Web Crypto / D1 API）
- 存储：D1（SQLite），表与索引见 `migrations/0001_init.sql`（训练数据）与 `migrations/0002_usage.sql`（匿名使用统计）
- 客户端**只持有**自己生成的 contributor token；管理凭据 `ADMIN_TOKEN` 只存在于 Worker secret

> **状态说明：2026-12-25 首次部署到 <https://hamtrain.2338680148.workers.dev>；
> 2026-12-27 随 v1.0.25 更新部署**（D1 数据库 `hamtrain`，`database_id` 见 `wrangler.toml`；
> 线上已依次执行 `0001_init.sql`、`0002_usage.sql`，匿名使用统计端点 `POST /v1/usage:ping`、
> `GET /v1/admin/usage` 已上线）。本仓库源码更新后需重新 `npx wrangler deploy`（有新迁移时先
> `npx wrangler d1 migrations apply hamtrain --remote`）才会生效。

## 目录

| 路径 | 作用 |
|------|------|
| `wrangler.toml` | Worker 名称、D1 绑定、迁移目录（含 `<DATABASE_ID>` 占位符） |
| `src/index.js` | 路由、鉴权、限流调用、D1 读写 |
| `src/validate.js` | 纯函数校验 / 规范化 / 去重哈希（可被 node 直接 import） |
| `src/ratelimit.js` | D1 计数表限流 + 加盐哈希（IP 限流 + installId 去标识） |
| `migrations/0001_init.sql` | 建表、索引、`content_hash` 唯一索引 |
| `migrations/0002_usage.sql` | 匿名使用统计两张表（`usage_installs` / `usage_daily`） |
| `tests/*.test.mjs` | `node --test`，用假 D1 桩，不需要 wrangler |

## 端点一览

| 方法 & 路径 | 鉴权 | 限流 |
|------------|------|------|
| `GET /v1/health` | 无 | — |
| `POST /v1/contributors:register` | contributor token | 5/时/IP |
| `POST /v1/samples:batch` | contributor token | 60/分/令牌 + 120/分/IP + 500 样本/时/令牌 + 全局 2 万样本/天 |
| `POST /v1/samples:withdraw` | contributor token | 30/分 |
| `GET /v1/contributors/me` | contributor token | 120/分 |
| `GET /v1/admin/samples?state=pending&limit=50` | `ADMIN_TOKEN` | 300/分 |
| `POST /v1/admin/samples/{id}:review` | `ADMIN_TOKEN` | 300/分 |
| `POST /v1/admin/contributors/{id}:block` | `ADMIN_TOKEN` | 300/分 |
| `POST /v1/usage:ping` | 无 | 60/时/IP |
| `GET /v1/admin/usage?days=30` | `ADMIN_TOKEN` | 300/分 |

错误体统一为 `{"schema":"hamcheckin.error/1","code":"...","message":"...","requestId":"..."}`；
429 额外带 `Retry-After` 头与 `retryAfterSeconds` 字段。服务端内部异常一律 500
`BACKEND_UNAVAILABLE`，不返回堆栈，排障靠 `requestId` + `npx wrangler tail`。

## 部署（照抄即可，约 15 分钟）

### 1. 账号与工具

1. 注册 Cloudflare 免费账号：<https://dash.cloudflare.com/sign-up>（不需要信用卡）。
2. 装 Node.js 18+（`node --version` 能出版本即可）。本项目**不需要** `npm install`：
   wrangler 用 `npx` 临时拉取即可。
3. 登录方式二选一：
   - **推荐给新手**：浏览器登录，`npx wrangler login` 会弹窗授权。
   - **无浏览器的服务器**：在 Dashboard → My Profile → API Tokens 建一个
     `Edit Cloudflare Workers` 模板的 Token，然后
     `set CLOUDFLARE_API_TOKEN=你的token` + `set CLOUDFLARE_ACCOUNT_ID=你的账号ID`（Windows CMD）。

以下命令都在**本目录**（`server/cloudflare`）执行。

### 2. 创建 D1 数据库

```powershell
npx wrangler d1 create hamtrain
```

输出里有一行 `database_id = "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx"`，复制它。

### 3. 填 `database_id`

打开 `wrangler.toml`，把 `database_id = "<DATABASE_ID>"` 换成刚复制的 UUID。
**必须换**——留着占位符，`wrangler deploy` 会报 `database_id must be a valid UUID`。

### 4. 建表（迁移）

```powershell
npx wrangler d1 migrations apply hamtrain --remote
```

看到 5 张表（`contributors` / `samples` / `rate_limits` / `usage_installs` / `usage_daily`）创建成功即可。
`--remote` 指线上库；本地调试用 `--local`。

> 已在线上跑过 `0001` 的库，新增匿名使用统计时只需再执行一次同一条命令：它只应用尚未执行的
> `0002_usage.sql`（全是 `CREATE TABLE IF NOT EXISTS`）。**必须先跑迁移再 `wrangler deploy`**，
> 否则新代码访问 `usage_*` 表会 500。

### 5. 写入两个 secret

```powershell
# 管理端口令：自己造一个长随机串，建议 32 字节以上
node -e "console.log(require('crypto').randomBytes(32).toString('base64url'))"
npx wrangler secret put ADMIN_TOKEN

# IP 限流哈希的盐：再生成一个随机串（不要和 ADMIN_TOKEN 相同）
npx wrangler secret put RATE_LIMIT_SALT
```

两条都会提示粘贴值。**不配 `ADMIN_TOKEN` 时管理端点一律 401（不会放行）**；
**不配 `RATE_LIMIT_SALT` 时注册端点与匿名使用统计上报（`/v1/usage:ping`）返回 503**
（按 IP 限流与 installId 哈希都无法安全实现，宁可拒绝也不做无盐哈希）。

### 6. 部署

```powershell
npx wrangler deploy
```

输出末尾给出 `https://hamtrain.<你的子域>.workers.dev` —— 这就是客户端的 endpoint。

### 7. 自测（上传 / 查询 / 撤回闭环）

```powershell
# 记下你自己的 endpoint；token 临时造一个（正式值由客户端本机生成）
$EP = "https://hamtrain.<你的子域>.workers.dev"
$TOKEN = node -e "console.log(require('crypto').randomBytes(32).toString('base64url'))"

# 7.1 探活：{"status":"ok","schema":"hamcheckin.health/1",...}
curl.exe -s "$EP/v1/health"

# 7.2 生成自测报文（本目录下会多出 4 个 json 文件）
#     contentHash 必须按契约 §4 的 14 段公式算，否则 422 CONTENT_HASH_MISMATCH
@'
import { computeContentHash } from "./src/validate.js";
import { writeFileSync } from "node:fs";
const s = { schema:"hamcheckin.training.sample/1", clientSampleId:"selftest-1",
  createdAt:"2026-12-20T08:02:11Z", confirmed:true, confirmedAt:"2026-12-20T08:02:30Z",
  origin:"rule", inputChannel:"keyboard", parserVersion:"native-rule/3.0.0",
  rawInputAvailable:true, rawInput:"BG4XXX 苏州 泉盛UV2 5W 59",
  tokens:["BG4XXX"], unmatched:[], noteOrigin:"none", noteRedacted:false,
  parsed:{callsign:{value:"BG4XXX",source:"token",confidence:0.95,raw:"BG4XXX",candidates:[]}},
  final:{callsign:"BG4XXX",qth:"苏州",device:"",antenna:"",power:"5W",signal:"59",note:""},
  changedFields:"", edits:[] };
s.contentHash = await computeContentHash(s);
writeFileSync("register.json", JSON.stringify({ schema:"hamcheckin.training.contributor/1",
  callsign:"", publicCallsign:false, consentVersion:"2026-12-a", clientVersion:"0.9.0" }), "utf8");
writeFileSync("body.json", JSON.stringify({ schema:"hamcheckin.training.batch/1", clientVersion:"0.9.0",
  sentAt:"2026-12-20T08:05:00Z",
  contributor:{callsign:"",publicCallsign:false,consentVersion:"2026-12-a"},
  samples:[s] }), "utf8");
writeFileSync("withdraw.json", JSON.stringify({ schema:"hamcheckin.training.withdraw/1",
  contentHashes:[s.contentHash] }), "utf8");
writeFileSync("review.json", JSON.stringify({ decision:"approve", reason:"" }), "utf8");
console.log("contentHash =", s.contentHash);
'@ | node --input-type=module

# 7.3 注册（首次 201，同 token 再跑 200）
curl.exe -s -X POST "$EP/v1/contributors:register" `
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" --data-binary "@register.json"

# 7.4 我的贡献（新账号全是 0）
curl.exe -s "$EP/v1/contributors/me" -H "Authorization: Bearer $TOKEN"
```

> 这里刻意用 `--data-binary "@文件"` 而不是 `-d '{"json"}'`：Windows PowerShell 5.1 会把
> 命令行里的双引号吃掉，文件形式在 PS 5.1 / PS 7 下都能用。另外要用 `curl.exe`，
> PowerShell 里的 `curl` 是 `Invoke-WebRequest` 的别名，参数完全不同。

```powershell
# 7.5 上传：results[0].status 应为 "accepted"，并拿到 serverSampleId
curl.exe -s -X POST "$EP/v1/samples:batch" `
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" --data-binary "@body.json"
```

**同样这条命令再跑一次**，`status` 应变成 `duplicate` 且 `serverSampleId` 不变、不重复入库 —— 这就是去重在起作用。

```powershell
# 7.6 撤回 → 期望 {"withdrawn":1,"unknown":0}
curl.exe -s -X POST "$EP/v1/samples:withdraw" `
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" --data-binary "@withdraw.json"

# 7.7 管理端审核（$ADMIN 换成你 put 进 secret 的值；<serverSampleId> 换成 7.5 的返回值）
$ADMIN = "<ADMIN_TOKEN>"
curl.exe -s "$EP/v1/admin/samples?state=pending&limit=10" -H "Authorization: Bearer $ADMIN"
curl.exe -s -X POST "$EP/v1/admin/samples/<serverSampleId>:review" `
  -H "Authorization: Bearer $ADMIN" -H "Content-Type: application/json" --data-binary "@review.json"
```

自测完把 `register.json` / `body.json` / `withdraw.json` / `review.json` 删掉，别提交进仓库。

### 8. 填客户端

客户端设置里只需要两个值：

| 设置 | 值 |
|------|-----|
| `training.contribution.endpoint` | 默认 `https://hamtrain.2338680148.workers.dev`（**不带** `/v1`、不带尾斜杠；客户端可改，显式清空并保存 = 禁用上传） |
| `training.contribution.token` | 客户端本机生成的 base64url 32 字节随机串（永不上传明文，服务端只存哈希） |

endpoint 留空 = 上传禁用（客户端 v1.0.25 起未改过设置时默认填入上方已部署地址；用户显式清空才保持空）。

## 免费套餐额度与写入模型（估算）

| 资源 | 免费额度（以 Cloudflare 官方 pricing / limits 页为准，这里不保证是最新数字） |
|------|-----------------------------------|
| Workers 请求 | 10 万/天 |
| Workers CPU | 每次调用 10 ms |
| D1 行写入 | 10 万/天 |
| D1 行读取 | 500 万/天 |
| D1 存储 | 5 GB |
| D1 单条语句绑定参数 | 上限较小；本实现所有 `IN (...)` 按 50 个占位符拼，留足余量 |
| D1 每次 invocation 的查询数 | **有上限，具体数值以官方 limits 页为准**；本实现按最保守的个位数往返设计 |

**写入模型：满批 50 条新样本 = 55 行写入**

| 组成 | 行数 |
|------|------|
| 样本行 | 50（每条 1 行） |
| 限流桶（令牌批次 / IP 批次 / 令牌样本·小时 / 全局日预算） | 4（每桶 1 行，窗口首次访问才写） |
| `contributors.last_seen_at` | 1 |

按此模型估算（**估算，不是容量承诺**）：

- 10 万行写入/天 ÷ 55 ≈ **1,800 个满批/天 ≈ 9 万样本/天**；
- 但 `globalDay.limit = 20000` 会先触顶，所以实际可用上限是 **2 万样本/天**（远低于写入额度）；
- 零散上传（每次 1 条）更省：约 4 行/次，10 万行 ≈ 2.5 万次/天。

一次满批的 D1 **往返是 7 次**：鉴权 1 + 限流 4 + 哈希预取 1 + `db.batch` 1。
50 条 INSERT 与 1 条 `last_seen` 更新都压在那一次 `db.batch` 里；
批内语句仍是 51 条——D1 单条语句绑定参数上限太小，23 列 × 50 行没法合成一条多行 VALUES。

`src/ratelimit.js` 的 `LIMITS` 是唯一调参处：
register 5/时/IP、batch 60/分/令牌、batchIp 120/分/IP、batchSamples 500 样本/时/令牌、
globalDay 20000 样本/天、withdraw 30/分、me 120/分、admin 300/分。
写入额度吃紧时先降 `batchSamples` 与 `globalDay`，别放宽分钟桶——那是防死循环重试的第一道闸。
`batchIp` 的存在意义是「换 token 轮换也绕不过同一出口」：只按令牌限流时，脚本换 token 就能继续打。

**被拒的请求不写行**：限流是一条条件 upsert
（`DO UPDATE ... WHERE count + n <= limit ... RETURNING`），判断与自增同一语句完成；
超限时整条语句不写、不返回行，429 不会把计数器继续推高。

**窗口清理**：`rate_limits` 按窗口累积，`wrangler.toml` 配了每天 03:17 UTC 的 cron
（`[triggers] crons`），`src/index.js` 的 `scheduled()` 负责删除 3 天前的窗口（保留 ≥2 天）。
cron 在免费套餐可用；想立刻清一次：

```powershell
npx wrangler d1 execute hamtrain --remote --command "DELETE FROM rate_limits"
```

## 常见报错对照

| 现象 | 原因 | 处理 |
|------|------|------|
| `database_id must be a valid UUID` | `wrangler.toml` 里还是 `<DATABASE_ID>` | 按步骤 3 换成真实 UUID |
| `D1_ERROR: no such table: contributors` | 迁移没跑，或跑到了本地库 | `npx wrangler d1 migrations apply hamtrain --remote` |
| `/v1/health` 返回 503 | D1 绑定名不是 `DB`，或库不存在 | 检查 `[[d1_databases]]` 的 `binding = "DB"` |
| 管理端点一直 401，令牌明明是对的 | `ADMIN_TOKEN` 没写入，或写入后没重新部署 | 重新 `npx wrangler secret put ADMIN_TOKEN` 再 `npx wrangler deploy` |
| 注册一直 503 `BACKEND_UNAVAILABLE` | 少了 `RATE_LIMIT_SALT`（或请求头没有 `CF-Connecting-IP`，本地 `wrangler dev` 才有这情况） | `npx wrangler secret put RATE_LIMIT_SALT` |
| 客户端收到 429 | 命中限流（令牌批次 / IP 批次 / 令牌样本·小时 / 全局日预算之一）；`Retry-After` 是该等的秒数 | 正常退避；自测反复打同一端点也会撞上，清 `rate_limits` 即可 |
| 422 `CONTENT_HASH_MISMATCH` | 客户端把 `sessionId`/浮点 confidence 或不同键序算进了哈希 | 严格按契约 §4 的 14 个 `parts` 重算；服务端不回显客户端哈希之外的任何东西 |
| 422 `PRIVACY_FIELD_VIOLATION` | 报文里带了 `sessionId` / `checkinId` / 路径 / token 等禁止字段，或 `rawInput`/`unmatched`/`note` 里还有未打码的 PII | 客户端隐私筛选/打码漏了；服务端是兜底，不改写字段 |
| 413 `BATCH_TOO_LARGE` / `PAYLOAD_TOO_LARGE` | 超 50 条或 256 KiB | 客户端拆批重试（每次减半，最低 1 条） |
| 415 `UNSUPPORTED_MEDIA_TYPE` | 少了 `Content-Type: application/json` | 补上 |

## 本版明确不支持的东西（客户端不要依赖）

- **`Idempotency-Key` / `X-Client-Version` 请求头**：Worker 不读它们。幂等靠 `contentHash`
  唯一索引 + 批次内预取实现，版本号取自请求体（`clientVersion`）。客户端如果发了这两个头
  不会有副作用，但**不要**把重试正确性建立在它们上面。
- **`TOKEN_REVOKED` 错误码**（令牌轮换/吊销）与 **`contributor_claims`**（贡献者认领/申诉）：
  下一版再做，`migrations/0001_init.sql` 尾部留了注释说明为什么先不建表——它们会改变对外
  错误码与审核语义，必须和客户端一起定，不能先落半张表。

## 回滚

```powershell
npx wrangler deployments list        # 看历史版本
npx wrangler rollback                # 回滚到上一个版本（也可 rollback <version-id>）
```

- Worker 代码回滚是秒级的；**D1 结构不随代码回滚**。`0001_init.sql` 全是 `CREATE ... IF NOT EXISTS`，
  新增迁移只做增量，所以代码回滚不会撞上结构消失。
- 真要动数据，先导出：`npx wrangler d1 export hamtrain --remote --output backup.sql`。
- 想彻底下线：`npx wrangler delete hamtrain`（D1 库要单独在 Dashboard 里删，数据不会自动清）。

## 本地开发与测试

```powershell
# 单元测试（假 D1，不需要账号、不需要 wrangler）
node --test "tests/*.test.mjs"        # 或在 hooks 里用 npm test

# 本地起服务（D1 会建在 .wrangler/ 本地目录，需要先 npx wrangler d1 migrations apply hamtrain --local）
npx wrangler dev
```

> Node 24 起 `node --test <目录>` 不再扫描目录，必须用 glob 或在该目录内直接跑 `node --test`。
> 在 `server/cloudflare` 下执行 `node --test` 是本仓库验证过的写法（35 项全过）。

## 数据与隐私（服务端视角）

- 只落库契约 §6 白名单字段；`sessionId` / `checkinId` / 场次名 / 工作簿路径 / 机器信息**不入库**，
  命中即 422 `PRIVACY_FIELD_VIOLATION`（其余未知键忽略，向前兼容）。
- **PII 兜底**：`rawInput` / `unmatched[]` / `final.note` 一旦出现手机号（11 位）、身份证（18 位）、
  邮箱、QQ/微信 模式，整批 422 `PRIVACY_FIELD_VIOLATION`，**服务端不改写字段**（改写会让
  contentHash 与客户端不一致）。客户端仍必须先打码，服务端这道只是兜底；错误体也不回显命中的原文。
- **跨贡献者去重不泄漏 id**：别人的样本命中 `contentHash` 时只回 `duplicate`，`serverSampleId` 置空。
- `contributor token` 只存 `SHA-256`；IP 只用 `HMAC-SHA256(RATE_LIMIT_SALT, ip)` 前 32 位十六进制，
  用于限流计数，不能反推明文。
- 贡献者呼号（`callsign`，仅管理员可见）与是否署名（`public_callsign`）分两列存；
  无呼号时 `publicCallsign` 强制为 `false`。重复注册会以最后一次提交的呼号/署名为准。
- 撤回不删行，只把 `status` 改为 `withdrawn`（可审计）；审核通过的行同样不删除。

### 匿名使用统计（`migrations/0002_usage.sql`）

回答「有多少人正在用」，**与贡献者身份完全无关**（无鉴权、不关联 contributor token）。

- **上报**：客户端每天最多一次 `POST /v1/usage:ping`，body 为
  `{"schema":"hamcheckin.usage.ping/1","installId":"<uuid v4 小写>","version":"1.0.25","platform":"win-x64"}`，
  成功返回 200 `{"schema":"hamcheckin.usage.ping/1","status":"ok"}`。
  `installId` 必须是 36 字符小写 UUID v4（`version` 必填，匹配 `^[0-9A-Za-z][0-9A-Za-z._+-]{0,31}$`；
  `platform` 可选、缺省 `""`，非空时匹配 `^[a-z0-9][a-z0-9-]{0,31}$`，如 `win-x64`）；
  同日同设备重复上报只刷新 `last_version`/`last_seen_at`，不新增行。
- **隐私**：**不存原始 `installId`、不存 IP 原文**。落库的是
  `install_hash = HMAC-SHA256(RATE_LIMIT_SALT, installId)` 前 32 位十六进制（复用现有 `RATE_LIMIT_SALT`，
  与 IP 限流哈希同一实现、同一 secret；没有新增 secret）。IP 只用于限流计数（同样只存加盐哈希）。
  管理端响应只含聚合计数，不含任何 install 哈希或 IP。
- **存储**：`usage_installs`（每台安装一行：`first_seen_at`/`last_seen_at`/`last_version`/`last_platform`）与
  `usage_daily`（`(day, install_hash)` 主键去重，`day` 为 UTC `YYYYMMDD`，`version` 记录当日首次上报的版本）。
  主键 `(day, install_hash)` 已以 `day` 为前缀，管理端按 day 范围查询直接走主键，不另建索引。
- **管理端**：`GET /v1/admin/usage`（`ADMIN_TOKEN`）返回
  `{"schema":"hamcheckin.usage.stats/1","generatedAt":"...Z","totalInstalls":N,"activeToday":N,"active7d":N,"active30d":N,"daily":[{"day":"YYYYMMDD","users":N}],"versions":[{"version":"1.0.25","users":N}]}`：
  - `totalInstalls` = `usage_installs` 总行数（受下方 365 天清理约束，即「最近 365 天出现过的安装数」）；
  - `activeToday` = 今天（UTC）在 `usage_daily` 出现过的不同 install 数；
  - `active7d` / `active30d` = 最近 7 / 30 个 UTC 日（含今天，`day >= today-6` / `today-29`）去重 install 数；
  - `daily` = 最近 `days` 天（含今天）每日去重 install 数，**按天升序、只列有记录的日期（不补 0）**；
  - `versions` = 最近 `days` 天活跃安装按其 `usage_installs.last_version` 分组的用户数
    （`users` 降序、`version` 升序）；`last_version` 是该安装最近一次上报的版本；
  - 可选 query `?days=N`（1..90，默认 30，越界夹取；非数字或非有限值如 `abc`/`Infinity` 回落 30）
    只控制 `daily` 与 `versions` 的窗口，三个 `active*` 口径固定不变。
- **保留期**：每天 cron 的 `scheduled()` 删除 `usage_daily.day < 今天-365天` 与
  `usage_installs.last_seen_at < 现在-365天` 的行（清理失败会让 cron 失败，与 `rate_limits` 清理一致）。
- 一次上报 = 1 次限流点查（按 IP 哈希）+ 1 次 `db.batch`（2 条写入语句：install upsert + daily 插入）；同日重复上报不新增 daily 行。
- **滥用与容量**：匿名 ping 每次携带新 `installId` 就会在 `usage_installs` 占一行并保留 365 天；单 IP 限流 60/时不能防 IP 轮换刷量，必要时后续再加全局日预算（当前未加）。
