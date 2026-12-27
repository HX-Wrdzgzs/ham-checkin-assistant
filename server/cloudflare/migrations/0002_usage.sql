-- HAM 点名助手 · 匿名使用统计（回答「有多少人正在用」）
-- 由 POST /v1/usage:ping 写入、GET /v1/admin/usage 聚合读取（见 src/index.js）。
--
-- 隐私约定：
--   * installId 与 IP 一样不落原文：install_hash = HMAC-SHA256(RATE_LIMIT_SALT, installId) 前 32 位十六进制。
--   * 时间一律 ISO-8601 UTC 文本（2026-12-20T08:02:11Z），字典序即时间序；day 用 YYYYMMDD（UTC，复用 ratelimit.js 的 dayKey）。
--
-- 索引：两张表的主键都已覆盖各自查询——
--   * usage_daily PRIMARY KEY (day, install_hash)：以 day 为前缀，按 day 范围过滤 / GROUP BY day 走主键顺序扫描；
--   * usage_installs PRIMARY KEY (install_hash)：管理端 count(*) 与管理员偶发调用可接受全表扫描，表行数 = 安装数（量级小），
--     故不为 last_seen_at 清理另建索引（少一个索引 = 每次上报少一次索引写）。

-- 每台安装一行：首次/最近出现时间与最近一次上报的版本、平台。totalInstalls = 本表行数（受 365 天保留期约束）。
CREATE TABLE IF NOT EXISTS usage_installs (
    install_hash  TEXT PRIMARY KEY,
    first_seen_at TEXT NOT NULL,
    last_seen_at  TEXT NOT NULL,
    last_version  TEXT NOT NULL DEFAULT '',
    last_platform TEXT NOT NULL DEFAULT ''
);

-- 每日活跃：同一安装同一天只一行（主键去重），version 记录当日首次上报的版本。
-- 管理端 activeToday / active7d / active30d / daily / versions 都从这里按 day 范围聚合。
CREATE TABLE IF NOT EXISTS usage_daily (
    day          TEXT NOT NULL,
    install_hash TEXT NOT NULL,
    version      TEXT NOT NULL DEFAULT '',
    PRIMARY KEY (day, install_hash)
);
