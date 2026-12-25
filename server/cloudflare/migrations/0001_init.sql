-- HAM 点名助手 · 众包训练数据接收服务 · D1 初始 schema
-- 契约来源：.git/opencode-team/20261220-1602-hamtrain/training-data-contracts/01-architect-contracts.md
--          §4 上传 API / §5 上传状态机 / §6 隐私筛选
--
-- 约定：
--   * 主键一律「前缀 + 12 位小写十六进制」（c_ / s_ / b_），由 Worker 侧 crypto.getRandomValues 生成。
--   * 时间一律 ISO-8601 UTC 文本（2026-12-20T08:02:11Z），字典序即时间序。
--   * 只落库契约 §6 白名单字段；sessionId / checkinId / session_name_hash / 工作簿路径等永不入库。

-- 贡献者：只存 token 的 SHA-256，token 本体永不落库（§4 鉴权头）。
-- callsign 与 public_callsign 分开两列：前者仅管理员可见，后者决定前台是否署名（§6 四种组合）。
CREATE TABLE IF NOT EXISTS contributors (
    contributor_id  TEXT    PRIMARY KEY,
    token_hash      TEXT    NOT NULL UNIQUE,
    state           TEXT    NOT NULL DEFAULT 'active' CHECK (state IN ('active','blocked')),
    callsign        TEXT    NOT NULL DEFAULT '',
    public_callsign INTEGER NOT NULL DEFAULT 0 CHECK (public_callsign IN (0,1)),
    consent_version TEXT    NOT NULL DEFAULT '',
    client_version  TEXT    NOT NULL DEFAULT '',
    created_at      TEXT    NOT NULL,
    last_seen_at    TEXT    NOT NULL,
    blocked_at      TEXT    NOT NULL DEFAULT '',
    blocked_reason  TEXT    NOT NULL DEFAULT ''
);

-- 样本：content_hash 唯一索引就是去重（幂等）实现（§4 末段）。
-- 首见者 status='pending'（待审核），同 hash 再次上传命中唯一索引 → 计入 duplicates，不重复入库。
-- status 生命周期：pending --approve--> accepted --withdraw--> withdrawn
--                 pending --reject--> rejected
-- 注：上传响应里的 "accepted" 表示「已接收并入待审队列」，与列里的 pending 不是同一层语义（见 README）。
-- confirmed 恒为 true（上传前置条件），故不单列；confirmed_at 保留用于训练侧时序分析。
CREATE TABLE IF NOT EXISTS samples (
    server_sample_id   TEXT    PRIMARY KEY,
    contributor_id     TEXT    NOT NULL REFERENCES contributors(contributor_id),
    batch_id           TEXT    NOT NULL DEFAULT '',
    content_hash       TEXT    NOT NULL UNIQUE,
    status             TEXT    NOT NULL DEFAULT 'pending'
                       CHECK (status IN ('pending','accepted','rejected','withdrawn')),
    received_at        TEXT    NOT NULL,
    client_version     TEXT    NOT NULL DEFAULT '',
    client_sample_id   TEXT    NOT NULL,
    created_at         TEXT    NOT NULL,
    confirmed_at       TEXT    NOT NULL DEFAULT '',
    origin             TEXT    NOT NULL CHECK (origin IN ('rule','manual','new')),
    input_channel      TEXT    NOT NULL CHECK (input_channel IN ('keyboard','speech','import')),
    parser_version     TEXT    NOT NULL DEFAULT '',
    raw_input_available INTEGER NOT NULL DEFAULT 0 CHECK (raw_input_available IN (0,1)),
    raw_input          TEXT    NOT NULL DEFAULT '',
    tokens_json        TEXT    NOT NULL DEFAULT '[]',
    unmatched_json     TEXT    NOT NULL DEFAULT '[]',
    note_origin        TEXT    NOT NULL DEFAULT 'none' CHECK (note_origin IN ('none','unmatched','manual')),
    note_redacted      INTEGER NOT NULL DEFAULT 0 CHECK (note_redacted IN (0,1)),
    parsed_json        TEXT    NOT NULL DEFAULT '{}',
    final_json         TEXT    NOT NULL DEFAULT '{}',
    changed_fields     TEXT    NOT NULL DEFAULT '',
    edits_json         TEXT    NOT NULL DEFAULT '[]',
    reviewed_at        TEXT    NOT NULL DEFAULT '',
    review_reason      TEXT    NOT NULL DEFAULT '',
    reviewed_by        TEXT    NOT NULL DEFAULT ''
);

CREATE INDEX IF NOT EXISTS idx_samples_status_received ON samples(status, received_at);
CREATE INDEX IF NOT EXISTS idx_samples_contributor     ON samples(contributor_id, status);

-- 限流计数：主键 (bucket, subject, window) 是点查，不需要扫描也不建额外索引，
-- 落在 D1 免费套餐的「按行读」预算内。window 是窗口标识而不是时间戳字符串比较：
--   日桶 20261220 / 小时桶 20261220T08 / 分钟桶 20261220T0805（UTC）。
-- 所有窗口都以 YYYYMMDD 开头，所以清理游标可以用日钥匙做字符串比较：
--   DELETE FROM rate_limits WHERE window < <三天前的日钥匙>
-- 由 src/index.js 的 scheduled() 每天跑一次（见 wrangler.toml [triggers]）。
-- subject：贡献者请求用 token_hash，register 与 batch 的 IP 桶用加盐 IP 哈希。
CREATE TABLE IF NOT EXISTS rate_limits (
    bucket TEXT    NOT NULL,
    subject TEXT   NOT NULL,
    window TEXT    NOT NULL,
    count  INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (bucket, subject, window)
);

-- 下一版预留（本版**不建**，避免堆半成品）：
--   * TOKEN_REVOKED：令牌轮换/吊销，需要 contributors 侧一个 revoked_at 与按 token_hash 的历史表；
--   * contributor_claims：贡献者认领/申诉（把匿名样本挂到呼号名下），需要独立的 claims 表与审核流。
-- 两者都会改变对外错误码与审核语义，必须与客户端一起定，不能先落半张表。
