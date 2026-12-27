// 众包训练数据接收服务 —— Cloudflare Worker（零运行时依赖：只用 fetch / Web Crypto / D1）
// 契约：training-data-contracts/01-architect-contracts.md §4（上传 API）、§5（状态机）、§6（隐私）
//
// 端点：
//   GET  /v1/health                     探活（无鉴权，顺带验证 D1 绑定）
//   POST /v1/contributors:register      注册贡献者令牌（5/时/IP）
//   POST /v1/samples:batch              批量上传（60/分/令牌 + 120/分/IP + 500 样本/时/令牌 + 全局日预算）
//   POST /v1/samples:withdraw           撤回（30/分）
//   GET  /v1/contributors/me            个人贡献状态（120/分）
//   POST /v1/usage:ping                 匿名使用统计上报（无鉴权，60/时/IP）
//   GET  /v1/admin/samples              管理端列表        ← 独立 ADMIN_TOKEN
//   POST /v1/admin/samples/{id}:review  审核 approve/reject
//   POST /v1/admin/contributors/{id}:block 封禁
//   GET  /v1/admin/usage                匿名使用统计（人数/日活/版本）   ← 独立 ADMIN_TOKEN
//   scheduled（cron）                   清理过期限流窗口与 365 天前的使用统计
//
// 所有错误体：{"schema":"hamcheckin.error/1","code":...,"message":...,"requestId":...}
// 内部异常一律 5xx BACKEND_UNAVAILABLE + 纯文本 message，绝不回传堆栈。

import {
  MAX_BODY_BYTES,
  ValidationError,
  normalizeBatch,
  normalizeRegister,
  normalizeWithdraw,
  normalizeUsagePing,
  normalizeReview,
  normalizeBlock,
} from './validate.js';
import { LIMITS, hit, hashSalted, dayKey } from './ratelimit.js';
import { constantTimeEquals, tokenHash } from './crypto.js';

const ERROR_SCHEMA = 'hamcheckin.error/1';
const BATCH_RESULT_SCHEMA = 'hamcheckin.training.batch.result/1';
const HEALTH_SCHEMA = 'hamcheckin.health/1';
const USAGE_PING_SCHEMA = 'hamcheckin.usage.ping/1';
const USAGE_STATS_SCHEMA = 'hamcheckin.usage.stats/1';
const SAMPLE_STATES = ['pending', 'accepted', 'rejected', 'withdrawn'];

// D1 单条语句的绑定参数上限是 100，所有 IN (...) 一律按 50 拼，留一半余量。
const PARAM_CHUNK = 50;
const DAY_MS = 24 * 60 * 60 * 1000;
// 限流窗口保留 3 天（复审要求 ≥2 天），每天 cron 清一次。
const RATE_LIMIT_RETENTION_MS = 3 * DAY_MS;
// 匿名使用统计保留 365 天：usage_daily 按 day、usage_installs 按 last_seen_at 清，保持免费额度友好。
const USAGE_RETENTION_MS = 365 * DAY_MS;

class RateLimitError extends ValidationError {
  constructor(retryAfterSeconds) {
    super('RATE_LIMITED', '请求过于频繁，请稍后重试', 429);
    this.retryAfterSeconds = retryAfterSeconds;
  }
}

export default {
  async fetch(request, env) {
    const ctx = { requestId: crypto.randomUUID(), now: Date.now() };
    try {
      return await route(request, env, ctx);
    } catch (err) {
      if (err instanceof RateLimitError) {
        return errorResponse(429, err.code, err.message, ctx.requestId, err.retryAfterSeconds);
      }
      if (err instanceof ValidationError) {
        return errorResponse(err.status, err.code, err.message, ctx.requestId);
      }
      // 不把堆栈、SQL、绑定名送到客户端；排障只靠 requestId + Worker 日志（wrangler tail 可看）。
      console.error(`[${ctx.requestId}]`, err);
      return errorResponse(500, 'BACKEND_UNAVAILABLE', '服务端内部错误，请稍后重试', ctx.requestId);
    }
  },

  // cron：清理过期限流窗口与 365 天前的匿名使用统计（见 wrangler.toml [triggers]）。
  // 失败必须抛出：让 cron 事件标记失败才有告警，否则表会无声涨大。
  async scheduled(controller, env) {
    const now = Date.now();
    const cutoff = dayKey(now - RATE_LIMIT_RETENTION_MS);
    const usageDayCutoff = dayKey(now - USAGE_RETENTION_MS);
    const usageIsoCutoff = new Date(now - USAGE_RETENTION_MS).toISOString().replace(/\.\d{3}Z$/, 'Z');
    try {
      await env.DB.prepare('DELETE FROM rate_limits WHERE window < ?').bind(cutoff).run();
      await env.DB.prepare('DELETE FROM usage_daily WHERE day < ?').bind(usageDayCutoff).run();
      await env.DB.prepare('DELETE FROM usage_installs WHERE last_seen_at < ?').bind(usageIsoCutoff).run();
    } catch (err) {
      console.error('过期数据清理失败', err);
      throw err;
    }
  },
};

async function route(request, env, ctx) {
  const url = new URL(request.url);
  const path = url.pathname.length > 1 ? url.pathname.replace(/\/+$/, '') : url.pathname;
  const method = request.method;

  if (path === '/v1/health') return allow(ctx, method, 'GET', () => handleHealth(env, ctx));
  if (path === '/v1/contributors:register') return allow(ctx, method, 'POST', () => handleRegister(request, env, ctx));
  if (path === '/v1/samples:batch') return allow(ctx, method, 'POST', () => handleBatch(request, env, ctx));
  if (path === '/v1/samples:withdraw') return allow(ctx, method, 'POST', () => handleWithdraw(request, env, ctx));
  if (path === '/v1/contributors/me') return allow(ctx, method, 'GET', () => handleMe(request, env, ctx));
  if (path === '/v1/usage:ping') return allow(ctx, method, 'POST', () => handleUsagePing(request, env, ctx));

  if (path === '/v1/admin/samples') return allow(ctx, method, 'GET', () => handleAdminList(request, env, ctx, url));
  if (path === '/v1/admin/usage') return allow(ctx, method, 'GET', () => handleAdminUsage(request, env, ctx, url));
  const review = /^\/v1\/admin\/samples\/(s_[0-9a-f]{12}):review$/.exec(path);
  if (review) return allow(ctx, method, 'POST', () => handleReview(request, env, ctx, review[1]));
  const block = /^\/v1\/admin\/contributors\/(c_[0-9a-f]{12}):block$/.exec(path);
  if (block) return allow(ctx, method, 'POST', () => handleBlock(request, env, ctx, block[1]));

  return json(404, { schema: ERROR_SCHEMA, code: 'NOT_FOUND', message: '端点不存在', requestId: ctx.requestId });
}

function allow(ctx, method, expected, run) {
  if (method !== expected) {
    return json(405, {
      schema: ERROR_SCHEMA,
      code: 'METHOD_NOT_ALLOWED',
      message: `只支持 ${expected}`,
      requestId: ctx.requestId,
    });
  }
  return run();
}

// ---------------------------------------------------------------- 健康检查

async function handleHealth(env, ctx) {
  try {
    await env.DB.prepare('SELECT 1 AS ok').first();
  } catch (err) {
    // D1 未绑定或迁移未执行时，探活必须失败，客户端据此回到「上传禁用」（契约 §4 第 5 行）。
    console.error(`[${ctx.requestId}] health: ${err?.message || err}`);
    return errorResponse(503, 'BACKEND_UNAVAILABLE', '数据库不可用', ctx.requestId);
  }
  return json(200, { status: 'ok', schema: HEALTH_SCHEMA, time: nowIso() });
}

// ---------------------------------------------------------------- 注册

async function handleRegister(request, env, ctx) {
  const token = bearerToken(request);
  if (!isTokenShaped(token)) throw new ValidationError('UNAUTHORIZED', '缺少或非法的贡献者令牌', 401);
  await enforce(env.DB, 'register', await ipSubject(request, env), ctx.now);

  const body = normalizeRegister(await readJsonBody(request));
  const hash = await tokenHash(token);
  const existing = await env.DB.prepare(
    'SELECT contributor_id, created_at FROM contributors WHERE token_hash = ?',
  ).bind(hash).first();

  if (existing) {
    // 契约 §4：同 token 重复注册 → 200 同 id（幂等，不消耗新身份）。
    // 用户名下的署名信息以最后一次注册为准：否则「先匿名、后填呼号」永远生效不了。
    await env.DB.prepare(
      `UPDATE contributors
          SET last_seen_at = ?, client_version = ?, callsign = ?, public_callsign = ?, consent_version = ?
        WHERE contributor_id = ?`,
    ).bind(
      nowIso(),
      body.clientVersion,
      body.callsign,
      body.publicCallsign ? 1 : 0,
      body.consentVersion,
      existing.contributor_id,
    ).run();
    return json(200, { contributorId: existing.contributor_id, createdAt: existing.created_at });
  }

  const contributorId = newId('c_');
  const now = nowIso();
  try {
    await env.DB.prepare(
      `INSERT INTO contributors
         (contributor_id, token_hash, state, callsign, public_callsign, consent_version, client_version, created_at, last_seen_at)
       VALUES (?, ?, 'active', ?, ?, ?, ?, ?, ?)`,
    ).bind(
      contributorId,
      hash,
      body.callsign,
      body.publicCallsign ? 1 : 0,
      body.consentVersion,
      body.clientVersion,
      now,
      now,
    ).run();
  } catch (err) {
    if (!isUniqueViolation(err)) throw err;
    // 并发重复注册：另一请求已插入，按幂等返回它。
    const row = await env.DB.prepare('SELECT contributor_id, created_at FROM contributors WHERE token_hash = ?')
      .bind(hash)
      .first();
    if (!row) throw err;
    return json(200, { contributorId: row.contributor_id, createdAt: row.created_at });
  }
  return json(201, { contributorId, createdAt: now });
}

// ---------------------------------------------------------------- 批量上传

async function handleBatch(request, env, ctx) {
  const contributor = await requireContributor(request, env);
  // 两道令牌无关的闸：换 token 也绕不过同一出口 IP 的批次桶与全局日预算。
  const ip = await ipSubject(request, env);
  await enforce(env.DB, 'batch', contributor.tokenHash, ctx.now);
  await enforce(env.DB, 'batchIp', ip, ctx.now);

  const body = await normalizeBatch(await readJsonBody(request), ctx.now);
  await enforce(env.DB, 'batchSamples', contributor.tokenHash, ctx.now, body.samples.length);
  await enforce(env.DB, 'globalDay', 'global', ctx.now, body.samples.length);

  const batchId = newId('b_');
  const receivedAt = nowIso();
  const results = await ingestSamples(env.DB, contributor, body, batchId, receivedAt);
  return json(200, { schema: BATCH_RESULT_SCHEMA, batchId, receivedAt, results });
}

// 满批 50 条新样本的 D1 调用：鉴权 1 + 限流 4 + 预取 1 + db.batch 1 = 7 次（不再逐条 SELECT+INSERT）。
async function ingestSamples(db, contributor, batch, batchId, receivedAt) {
  const existing = await fetchExistingByHash(db, [...new Set(batch.samples.map((s) => s.contentHash))]);

  const items = [];
  const inBatch = new Map(); // 同一批里重复出现的同 hash：只插第一次
  for (const sample of batch.samples) {
    const row = existing.get(sample.contentHash);
    if (row) {
      items.push({ sample, row });
      continue;
    }
    const first = inBatch.get(sample.contentHash);
    if (first) {
      items.push({
        sample,
        row: { server_sample_id: first.serverSampleId, status: 'pending', contributor_id: contributor.contributorId },
      });
      continue;
    }
    const item = { sample, serverSampleId: newId('s_') };
    inBatch.set(sample.contentHash, item);
    items.push(item);
  }

  let pending = items.filter((item) => !item.row);
  if (pending.length === 0) {
    await touchContributor(db, contributor.contributorId, receivedAt);
    return items.map((item) => resultFor(item, contributor));
  }

  try {
    await insertSamples(db, contributor, batch, batchId, receivedAt, pending);
  } catch (err) {
    if (!isUniqueViolation(err)) throw err;
    // 并发重复：同 hash 被另一请求抢先插入（db.batch 是事务，这里没有半插状态）。
    // 重新预取，已存在的按 duplicate 处理，剩下的补插一次。
    const recheck = await fetchExistingByHash(db, pending.map((item) => item.sample.contentHash));
    for (const item of pending) {
      const row = recheck.get(item.sample.contentHash);
      if (row) item.row = row;
    }
    const retry = items.filter((item) => !item.row);
    if (retry.length > 0) await insertSamples(db, contributor, batch, batchId, receivedAt, retry);
    // 冲突重试后把结果对齐到真正落库的行：批内重复项此前拿的是临时 id，可能指向没插进去的样本。
    const settled = await fetchExistingByHash(db, batch.samples.map((s) => s.contentHash));
    for (const item of items) {
      const row = settled.get(item.sample.contentHash);
      if (row) item.row = row;
    }
  }
  return items.map((item) => resultFor(item, contributor));
}

async function fetchExistingByHash(db, hashes) {
  const found = new Map();
  for (const chunk of chunked(hashes, PARAM_CHUNK)) {
    const rows = await db
      .prepare(
        `SELECT server_sample_id, status, contributor_id, content_hash FROM samples
          WHERE content_hash IN (${chunk.map(() => '?').join(',')})`,
      )
      .bind(...chunk)
      .all();
    for (const row of rows?.results ?? []) found.set(row.content_hash, row);
  }
  return found;
}

async function insertSamples(db, contributor, batch, batchId, receivedAt, items) {
  const statements = items.map((item) =>
    insertStatement(db, contributor, item.sample, batch, batchId, receivedAt, item.serverSampleId),
  );
  statements.push(db.prepare('UPDATE contributors SET last_seen_at = ? WHERE contributor_id = ?')
    .bind(receivedAt, contributor.contributorId));
  // 一条 db.batch = 一次往返；D1 每行 23 个绑定参数，超过单语句 100 参数上限，无法合成多行 VALUES。
  await db.batch(statements);
}

function insertStatement(db, contributor, sample, batch, batchId, receivedAt, serverSampleId) {
  return db.prepare(
    `INSERT INTO samples
       (server_sample_id, contributor_id, batch_id, content_hash, status, received_at, client_version,
        client_sample_id, created_at, confirmed_at, origin, input_channel, parser_version,
        raw_input_available, raw_input, tokens_json, unmatched_json, note_origin, note_redacted,
        parsed_json, final_json, changed_fields, edits_json)
     VALUES (?, ?, ?, ?, 'pending', ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
  ).bind(
    serverSampleId,
    contributor.contributorId,
    batchId,
    sample.contentHash,
    receivedAt,
    batch.clientVersion,
    sample.clientSampleId,
    sample.createdAt,
    sample.confirmedAt,
    sample.origin,
    sample.inputChannel,
    sample.parserVersion,
    sample.rawInputAvailable ? 1 : 0,
    sample.rawInput,
    JSON.stringify(sample.tokens),
    JSON.stringify(sample.unmatched),
    sample.noteOrigin,
    sample.noteRedacted ? 1 : 0,
    JSON.stringify(sample.parsed),
    JSON.stringify(sample.final),
    sample.changedFields,
    JSON.stringify(sample.edits),
  );
}

async function touchContributor(db, contributorId, at) {
  await db.prepare('UPDATE contributors SET last_seen_at = ? WHERE contributor_id = ?').bind(at, contributorId).run();
}

function resultFor(item, contributor) {
  if (item.row) return duplicateResult(item.sample, item.row, contributor);
  return {
    clientSampleId: item.sample.clientSampleId,
    contentHash: item.sample.contentHash,
    status: 'accepted',
    serverSampleId: item.serverSampleId,
    reasonCode: '',
    reason: '',
  };
}

function duplicateResult(sample, row, contributor) {
  const own = row.contributor_id === contributor.contributorId;
  // 契约 §4：同 token 同 hash 视为重试，返回原 serverSampleId；
  // 但别人的样本 id 不能回给上传者（跨贡献者去重命中时置空，只是告知「这条已经有人传过」）。
  const rejectedByReview = own && row.status === 'rejected';
  return {
    clientSampleId: sample.clientSampleId,
    contentHash: sample.contentHash,
    status: rejectedByReview ? 'sampled_out' : 'duplicate',
    serverSampleId: own ? row.server_sample_id : '',
    reasonCode: rejectedByReview ? 'REVIEW_REJECTED' : '',
    reason: '',
  };
}

// ---------------------------------------------------------------- 撤回

async function handleWithdraw(request, env, ctx) {
  const contributor = await requireContributor(request, env);
  await enforce(env.DB, 'withdraw', contributor.tokenHash, ctx.now);

  const body = normalizeWithdraw(await readJsonBody(request));
  const ids = [...new Set(body.serverSampleIds)];
  const hashes = [...new Set(body.contentHashes)];

  // 逐项判存在性（不再用「集合相减」）：不存在的算 unknown，
  // 已撤回的既不算 unknown 也不算本次 withdrawn。
  const ownIds = await fetchOwnStatuses(env.DB, contributor.contributorId, 'server_sample_id', ids);
  const ownHashes = await fetchOwnStatuses(env.DB, contributor.contributorId, 'content_hash', hashes);

  let unknown = 0;
  for (const id of ids) if (!ownIds.has(id)) unknown += 1;
  for (const hash of hashes) if (!ownHashes.has(hash)) unknown += 1;

  const idsToFlip = ids.filter((id) => ownIds.get(id) && ownIds.get(id) !== 'withdrawn');
  const hashesToFlip = hashes.filter((h) => ownHashes.get(h) && ownHashes.get(h) !== 'withdrawn');

  let withdrawn = 0;
  // 只能撤自己的；已入库的行不删除，只改标 withdrawn（契约 §4 第 3 行）。
  for (const chunk of chunked(idsToFlip, PARAM_CHUNK)) {
    const res = await env.DB.prepare(
      `UPDATE samples SET status = 'withdrawn'
        WHERE contributor_id = ? AND status <> 'withdrawn'
          AND server_sample_id IN (${chunk.map(() => '?').join(',')})`,
    ).bind(contributor.contributorId, ...chunk).run();
    withdrawn += Number(res?.meta?.changes ?? 0);
  }
  for (const chunk of chunked(hashesToFlip, PARAM_CHUNK)) {
    const res = await env.DB.prepare(
      `UPDATE samples SET status = 'withdrawn'
        WHERE contributor_id = ? AND status <> 'withdrawn'
          AND content_hash IN (${chunk.map(() => '?').join(',')})`,
    ).bind(contributor.contributorId, ...chunk).run();
    withdrawn += Number(res?.meta?.changes ?? 0);
  }
  return json(200, { withdrawn, unknown });
}

async function fetchOwnStatuses(db, contributorId, column, keys) {
  const statuses = new Map();
  for (const chunk of chunked(keys, PARAM_CHUNK)) {
    const rows = await db
      .prepare(
        `SELECT ${column} AS key, status FROM samples
          WHERE contributor_id = ? AND ${column} IN (${chunk.map(() => '?').join(',')})`,
      )
      .bind(contributorId, ...chunk)
      .all();
    for (const row of rows?.results ?? []) statuses.set(row.key, row.status);
  }
  return statuses;
}

// ---------------------------------------------------------------- 我的贡献

async function handleMe(request, env, ctx) {
  const contributor = await requireContributor(request, env);
  await enforce(env.DB, 'me', contributor.tokenHash, ctx.now);

  const rows = await env.DB.prepare(
    'SELECT status, COUNT(*) AS n FROM samples WHERE contributor_id = ? GROUP BY status',
  ).bind(contributor.contributorId).all();
  const stats = { uploaded: 0, accepted: 0, pending: 0, rejected: 0, withdrawn: 0 };
  for (const row of rows?.results ?? []) {
    const n = Number(row.n);
    if (SAMPLE_STATES.includes(row.status)) stats[row.status] = n;
    stats.uploaded += n;
  }
  return json(200, {
    contributorId: contributor.contributorId,
    state: contributor.state,
    stats,
    publicCallsign: contributor.publicCallsign,
  });
}

// ---------------------------------------------------------------- 匿名使用统计

async function handleUsagePing(request, env, ctx) {
  // 按 IP 哈希限流（与 register 同一道闸）；RATE_LIMIT_SALT 缺失时 ipSubject 已经返回 503。
  await enforce(env.DB, 'usagePing', await ipSubject(request, env), ctx.now);

  const body = normalizeUsagePing(await readJsonBody(request));
  const installHash = await hashSalted(body.installId, requireSalt(env));
  const now = nowIso();
  const day = dayKey(ctx.now);
  // 一条 db.batch = 一次 D1 往返：install 行首见插入、再见只刷新 last_*；daily 同日冲突直接忽略（不新增行、不重复写版本）。
  await env.DB.batch([
    env.DB.prepare(
      `INSERT INTO usage_installs (install_hash, first_seen_at, last_seen_at, last_version, last_platform)
       VALUES (?, ?, ?, ?, ?)
       ON CONFLICT (install_hash) DO UPDATE SET
         last_seen_at = excluded.last_seen_at,
         last_version = excluded.last_version,
         last_platform = excluded.last_platform`,
    ).bind(installHash, now, now, body.version, body.platform),
    env.DB.prepare(
      `INSERT INTO usage_daily (day, install_hash, version) VALUES (?, ?, ?)
       ON CONFLICT (day, install_hash) DO NOTHING`,
    ).bind(day, installHash, body.version),
  ]);
  return json(200, { schema: USAGE_PING_SCHEMA, status: 'ok' });
}

// ---------------------------------------------------------------- 管理端

async function handleAdminList(request, env, ctx, url) {
  await requireAdmin(request, env);
  await enforce(env.DB, 'admin', 'admin', ctx.now);

  const state = url.searchParams.get('state') || 'pending';
  if (!SAMPLE_STATES.includes(state)) {
    throw new ValidationError('VALIDATION_FAILED', `state 必须是 ${SAMPLE_STATES.join('|')} 之一`);
  }
  const requestedLimit = Number(url.searchParams.get('limit') || 50);
  const limit = Number.isFinite(requestedLimit) ? Math.min(100, Math.max(1, Math.trunc(requestedLimit))) : 50;

  const rows = await env.DB.prepare(
    `SELECT s.server_sample_id, s.status, s.received_at, s.created_at, s.content_hash, s.client_version,
            s.origin, s.input_channel, s.parser_version, s.raw_input_available, s.raw_input,
            s.tokens_json, s.unmatched_json, s.note_origin, s.note_redacted, s.parsed_json, s.final_json,
            s.changed_fields, s.edits_json, s.reviewed_at, s.review_reason, s.reviewed_by,
            s.contributor_id, c.callsign AS contributor_callsign, c.public_callsign
       FROM samples s JOIN contributors c ON c.contributor_id = s.contributor_id
      WHERE s.status = ?
      ORDER BY s.received_at ASC
      LIMIT ?`,
  ).bind(state, limit).all();

  return json(200, {
    schema: 'hamcheckin.training.admin.samples/1',
    state,
    items: (rows?.results ?? []).map((row) => ({
      serverSampleId: row.server_sample_id,
      status: row.status,
      contributorId: row.contributor_id,
      contributorCallsign: row.contributor_callsign,
      publicCallsign: row.public_callsign === 1 && row.contributor_callsign !== '',
      contentHash: row.content_hash,
      clientVersion: row.client_version,
      receivedAt: row.received_at,
      createdAt: row.created_at,
      origin: row.origin,
      inputChannel: row.input_channel,
      parserVersion: row.parser_version,
      rawInputAvailable: row.raw_input_available === 1,
      rawInput: row.raw_input,
      tokens: parseJson(row.tokens_json, []),
      unmatched: parseJson(row.unmatched_json, []),
      noteOrigin: row.note_origin,
      noteRedacted: row.note_redacted === 1,
      parsed: parseJson(row.parsed_json, {}),
      final: parseJson(row.final_json, {}),
      changedFields: row.changed_fields,
      edits: parseJson(row.edits_json, []),
      reviewedAt: row.reviewed_at,
      reviewReason: row.review_reason,
      reviewedBy: row.reviewed_by,
    })),
  });
}

// 匿名使用统计：?days=N（1..90，默认 30，越界夹取；非数字或非有限值如 abc / Infinity 回落 30）只控制 daily 与 versions 的窗口；
// activeToday / active7d / active30d 语义固定（今天 / 最近 7 个 UTC 日 / 最近 30 个 UTC 日，去重 install）。
// daily 只列有记录的日期（按 day 升序，不补 0）；versions 取窗口内活跃安装的 usage_installs.last_version 分组。
async function handleAdminUsage(request, env, ctx, url) {
  await requireAdmin(request, env);
  await enforce(env.DB, 'admin', 'admin', ctx.now);

  const requestedDays = Number(url.searchParams.get('days') || 30);
  const days = Number.isFinite(requestedDays) ? Math.min(90, Math.max(1, Math.trunc(requestedDays))) : 30;
  const windowStart = dayKey(ctx.now - (days - 1) * DAY_MS);
  const day7 = dayKey(ctx.now - 6 * DAY_MS);
  const day30 = dayKey(ctx.now - 29 * DAY_MS);

  const total = await env.DB.prepare('SELECT COUNT(*) AS n FROM usage_installs').first();
  const dailyRows = await env.DB.prepare(
    'SELECT day, COUNT(*) AS users FROM usage_daily WHERE day >= ? GROUP BY day ORDER BY day ASC',
  ).bind(windowStart).all();
  const todayRow = await env.DB.prepare(
    'SELECT COUNT(DISTINCT install_hash) AS n FROM usage_daily WHERE day >= ?',
  ).bind(dayKey(ctx.now)).first();
  const weekRow = await env.DB.prepare(
    'SELECT COUNT(DISTINCT install_hash) AS n FROM usage_daily WHERE day >= ?',
  ).bind(day7).first();
  const monthRow = await env.DB.prepare(
    'SELECT COUNT(DISTINCT install_hash) AS n FROM usage_daily WHERE day >= ?',
  ).bind(day30).first();
  const versionRows = await env.DB.prepare(
    `SELECT i.last_version AS version, COUNT(*) AS users
       FROM usage_installs i
       JOIN (SELECT DISTINCT install_hash FROM usage_daily WHERE day >= ?) d
         ON d.install_hash = i.install_hash
      GROUP BY i.last_version
      ORDER BY users DESC, version ASC`,
  ).bind(windowStart).all();

  return json(200, {
    schema: USAGE_STATS_SCHEMA,
    generatedAt: nowIso(),
    totalInstalls: Number(total?.n ?? 0),
    activeToday: Number(todayRow?.n ?? 0),
    active7d: Number(weekRow?.n ?? 0),
    active30d: Number(monthRow?.n ?? 0),
    daily: (dailyRows?.results ?? []).map((row) => ({ day: row.day, users: Number(row.users) })),
    versions: (versionRows?.results ?? []).map((row) => ({ version: row.version, users: Number(row.users) })),
  });
}

async function handleReview(request, env, ctx, serverSampleId) {
  await requireAdmin(request, env);
  await enforce(env.DB, 'admin', 'admin', ctx.now);

  const body = normalizeReview(await readJsonBody(request));
  const status = body.decision === 'approve' ? 'accepted' : 'rejected';
  const reviewedAt = nowIso();
  // 已撤回的样本不再被审核态覆盖；其余状态允许改判（二次审核）。
  const res = await env.DB.prepare(
    `UPDATE samples SET status = ?, reviewed_at = ?, review_reason = ?, reviewed_by = 'admin'
      WHERE server_sample_id = ? AND status <> 'withdrawn'`,
  ).bind(status, reviewedAt, body.reason, serverSampleId).run();
  if (Number(res?.meta?.changes ?? 0) === 0) {
    throw new ValidationError('NOT_FOUND', '样本不存在或已撤回', 404);
  }
  return json(200, { serverSampleId, status, reviewedAt, reason: body.reason });
}

async function handleBlock(request, env, ctx, contributorId) {
  await requireAdmin(request, env);
  await enforce(env.DB, 'admin', 'admin', ctx.now);

  const body = normalizeBlock(await readJsonBody(request));
  const blockedAt = nowIso();
  const res = await env.DB.prepare(
    `UPDATE contributors SET state = 'blocked', blocked_at = ?, blocked_reason = ? WHERE contributor_id = ?`,
  ).bind(blockedAt, body.reason, contributorId).run();
  if (Number(res?.meta?.changes ?? 0) === 0) {
    throw new ValidationError('NOT_FOUND', '贡献者不存在', 404);
  }
  return json(200, { contributorId, state: 'blocked', blockedAt, reason: body.reason });
}

// ---------------------------------------------------------------- 鉴权 / 限流 / IO 公共件

async function requireContributor(request, env) {
  const token = bearerToken(request);
  if (!isTokenShaped(token)) throw new ValidationError('UNAUTHORIZED', '缺少或非法的贡献者令牌', 401);
  const hash = await tokenHash(token);
  const row = await env.DB.prepare(
    'SELECT contributor_id, state, public_callsign FROM contributors WHERE token_hash = ?',
  ).bind(hash).first();
  if (!row) throw new ValidationError('UNAUTHORIZED', '未注册的贡献者令牌', 401);
  if (row.state === 'blocked') throw new ValidationError('CONTRIBUTOR_BLOCKED', '该贡献者已被封禁', 403);
  return {
    contributorId: row.contributor_id,
    state: row.state,
    publicCallsign: row.public_callsign === 1,
    tokenHash: hash,
  };
}

async function requireAdmin(request, env) {
  const expected = env.ADMIN_TOKEN || '';
  const provided = bearerToken(request);
  // ADMIN_TOKEN 未配置 = 管理面关闭：401 而不是放行（禁止「忘配 secret 等于裸奔」）。
  if (!expected || !provided) throw new ValidationError('UNAUTHORIZED', '管理凭据无效', 401);
  if (!(await constantTimeEquals(expected, provided))) {
    throw new ValidationError('UNAUTHORIZED', '管理凭据无效', 401);
  }
}

// IP 只以加盐 HMAC 形式进限流表；salt 缺失时拒绝服务而不是退化成无盐哈希。
function requireSalt(env) {
  const salt = env.RATE_LIMIT_SALT || '';
  if (!salt) throw new ValidationError('BACKEND_UNAVAILABLE', '服务端未配置 RATE_LIMIT_SALT，拒绝接收', 503);
  return salt;
}

async function ipSubject(request, env) {
  const salt = requireSalt(env);
  const ip = request.headers.get('CF-Connecting-IP') || '';
  if (!ip) throw new ValidationError('BACKEND_UNAVAILABLE', '缺少 CF-Connecting-IP，无法按 IP 限流', 503);
  return hashSalted(ip, salt);
}

async function enforce(db, bucket, subject, now, amount = 1) {
  const { limit, windowMs } = LIMITS[bucket];
  const res = await hit(db, { bucket, subject, limit, windowMs, amount, now });
  if (!res.allowed) throw new RateLimitError(res.retryAfterSeconds);
}

function bearerToken(request) {
  const header = request.headers.get('Authorization') || '';
  const match = /^Bearer\s+(\S+)$/i.exec(header);
  return match ? match[1] : '';
}

// 契约 §4：contributor token = base64url 编码的 32B CSPRNG（43 字符）。范围放宽到 32..128，
// 以便将来换长度时不必改服务端，但仍然挡住空串与明显垃圾。
function isTokenShaped(token) {
  return /^[A-Za-z0-9_-]{32,128}$/.test(token);
}

async function readJsonBody(request) {
  const contentType = request.headers.get('Content-Type') || '';
  if (!/^application\/json\b/i.test(contentType)) {
    throw new ValidationError('UNSUPPORTED_MEDIA_TYPE', 'Content-Type 必须是 application/json', 415);
  }
  const declared = Number(request.headers.get('Content-Length') || 0);
  if (declared > MAX_BODY_BYTES) {
    throw new ValidationError('PAYLOAD_TOO_LARGE', `单请求上限 ${MAX_BODY_BYTES / 1024} KiB`, 413);
  }
  const buffer = await request.arrayBuffer();
  if (buffer.byteLength > MAX_BODY_BYTES) {
    throw new ValidationError('PAYLOAD_TOO_LARGE', `单请求上限 ${MAX_BODY_BYTES / 1024} KiB`, 413);
  }
  if (buffer.byteLength === 0) throw new ValidationError('INVALID_JSON', '请求体为空', 400);
  try {
    return JSON.parse(new TextDecoder().decode(buffer));
  } catch {
    throw new ValidationError('INVALID_JSON', '请求体不是合法 JSON', 400);
  }
}

function json(status, body, extraHeaders = {}) {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json; charset=utf-8', ...extraHeaders },
  });
}

function errorResponse(status, code, message, requestId, retryAfterSeconds) {
  const body = { schema: ERROR_SCHEMA, code, message, requestId };
  const headers = {};
  if (retryAfterSeconds !== undefined) {
    body.retryAfterSeconds = retryAfterSeconds;
    headers['Retry-After'] = String(retryAfterSeconds);
  }
  return json(status, body, headers);
}

function newId(prefix) {
  const bytes = crypto.getRandomValues(new Uint8Array(6));
  return prefix + [...bytes].map((b) => b.toString(16).padStart(2, '0')).join('');
}

function nowIso() {
  return new Date().toISOString().replace(/\.\d{3}Z$/, 'Z');
}

function chunked(list, size) {
  const out = [];
  for (let i = 0; i < list.length; i += size) out.push(list.slice(i, i + size));
  return out;
}

function parseJson(text, fallback) {
  try {
    return JSON.parse(text);
  } catch {
    return fallback;
  }
}

// D1/workerd 抛出的是 `D1_ERROR`，唯一约束的细分码在 cause 上。以 code 为准，
// 只保留一条极窄的文本兜底，避免把并发去重退化成 500（错误面不是契约，不赌单一形状）。
function isUniqueViolation(err) {
  const code = err?.cause?.code ?? err?.code ?? '';
  if (code === 'SQLITE_CONSTRAINT_UNIQUE' || code === 'SQLITE_CONSTRAINT_PRIMARYKEY') return true;
  return /UNIQUE constraint failed/i.test(String(err?.cause?.message ?? err?.message ?? ''));
}
