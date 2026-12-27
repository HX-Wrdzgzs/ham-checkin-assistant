// 服务端纯逻辑测试：node --test，不依赖 wrangler、不依赖真实 D1（用 tests/fake-d1.mjs 桩）。
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

import worker from '../src/index.js';
import { computeContentHash } from '../src/validate.js';
import { hashSalted, windowKey, hit, dayKey } from '../src/ratelimit.js';
import { createFakeD1 } from './fake-d1.mjs';

const ENDPOINT = 'https://hamtrain.example.workers.dev';
const TOKEN = 'A'.repeat(43); // base64url(32B) 形状的假令牌
const OTHER_TOKEN = 'B'.repeat(43);
const ADMIN = 'admin-token-for-tests';

function makeEnv(overrides = {}) {
  const { DB, state, stats } = createFakeD1();
  return { DB, state, stats, RATE_LIMIT_SALT: 'test-salt', ADMIN_TOKEN: ADMIN, ...overrides };
}

function makeRequest(path, { method = 'GET', token = TOKEN, body, contentType = 'application/json; charset=utf-8', ip = '203.0.113.7' } = {}) {
  const headers = { 'CF-Connecting-IP': ip };
  if (token) headers.Authorization = `Bearer ${token}`;
  if (body !== undefined) headers['Content-Type'] = contentType;
  return new Request(`${ENDPOINT}${path}`, {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
  });
}

async function call(env, path, opts) {
  const res = await worker.fetch(makeRequest(path, opts), env);
  const text = await res.text();
  return { res, status: res.status, body: text ? JSON.parse(text) : null };
}

async function makeSample(overrides = {}) {
  const sample = {
    schema: 'hamcheckin.training.sample/1',
    clientSampleId: 'cs_1',
    createdAt: '2026-12-20T08:02:11Z',
    confirmed: true,
    confirmedAt: '2026-12-20T08:02:30Z',
    origin: 'rule',
    inputChannel: 'keyboard',
    parserVersion: 'native-rule/3.0.0',
    rawInputAvailable: true,
    rawInput: 'BG4XXX 苏州 泉盛UV2 5W 59',
    tokens: ['BG4XXX', '苏州'],
    unmatched: [],
    noteOrigin: 'none',
    noteRedacted: false,
    parsed: { callsign: { value: 'BG4XXX', source: 'token', confidence: 0.95, raw: 'BG4XXX', candidates: [] } },
    final: { callsign: 'BG4XXX', qth: '苏州', device: '', antenna: '', power: '5W', signal: '59', note: '' },
    changedFields: '',
    edits: [],
    ...overrides,
  };
  sample.contentHash = await computeContentHash(sample);
  return sample;
}

function batchBody(samples, contributor = {}) {
  return {
    schema: 'hamcheckin.training.batch/1',
    clientVersion: '0.9.0',
    sentAt: '2026-12-20T08:05:00Z',
    contributor: { callsign: 'BG4XXX', publicCallsign: false, consentVersion: '2026-12-a', ...contributor },
    samples,
  };
}

const REGISTER_BODY = {
  schema: 'hamcheckin.training.contributor/1',
  callsign: 'BG4XXX',
  publicCallsign: false,
  consentVersion: '2026-12-a',
  clientVersion: '0.9.0',
};

async function setup() {
  const env = makeEnv();
  const reg = await call(env, '/v1/contributors:register', { method: 'POST', body: REGISTER_BODY });
  assert.equal(reg.status, 201);
  return { env, contributorId: reg.body.contributorId };
}

test('健康检查：D1 可用返回 200，绑定失效返回 503', async () => {
  const ok = await call(makeEnv(), '/v1/health');
  assert.equal(ok.status, 200);
  assert.equal(ok.body.status, 'ok');
  assert.equal(ok.body.schema, 'hamcheckin.health/1');

  const broken = makeEnv({ DB: { prepare() { throw new Error('D1 binding missing'); } } });
  const bad = await call(broken, '/v1/health');
  assert.equal(bad.status, 503);
  assert.equal(bad.body.code, 'BACKEND_UNAVAILABLE');
  assert.ok(!JSON.stringify(bad.body).includes('D1 binding missing'), '不得回传内部错误文本');
});

test('注册：首次 201，同 token 重复注册 200 且 id 不变', async () => {
  const env = makeEnv();
  const first = await call(env, '/v1/contributors:register', { method: 'POST', body: REGISTER_BODY });
  assert.equal(first.status, 201);
  assert.match(first.body.contributorId, /^c_[0-9a-f]{12}$/);

  const second = await call(env, '/v1/contributors:register', { method: 'POST', body: REGISTER_BODY });
  assert.equal(second.status, 200);
  assert.equal(second.body.contributorId, first.body.contributorId);
  assert.equal(env.state.contributors.length, 1);
  // token 本体不落库，只存 SHA-256
  assert.equal(env.state.contributors[0].token_hash.length, 64);
  assert.notEqual(env.state.contributors[0].token_hash, TOKEN);
});

test('注册：未配置 RATE_LIMIT_SALT 时显式 503，不静默跳过限流', async () => {
  const env = makeEnv({ RATE_LIMIT_SALT: '' });
  const res = await call(env, '/v1/contributors:register', { method: 'POST', body: REGISTER_BODY });
  assert.equal(res.status, 503);
  assert.equal(res.body.code, 'BACKEND_UNAVAILABLE');
});

test('批量上传：正常样本 accepted 并落库为 pending', async () => {
  const { env } = await setup();
  const sample = await makeSample();
  const res = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([sample]) });
  assert.equal(res.status, 200);
  assert.equal(res.body.schema, 'hamcheckin.training.batch.result/1');
  assert.match(res.body.batchId, /^b_[0-9a-f]{12}$/);
  assert.equal(res.body.results.length, 1);
  assert.equal(res.body.results[0].status, 'accepted');
  assert.match(res.body.results[0].serverSampleId, /^s_[0-9a-f]{12}$/);
  assert.equal(env.state.samples.length, 1);
  assert.equal(env.state.samples[0].status, 'pending');
  assert.equal(env.state.samples[0].raw_input, sample.rawInput);
});

test('批量上传：同 contentHash 重复时计入 duplicate 且不重复入库', async () => {
  const { env } = await setup();
  const sample = await makeSample();
  const first = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([sample]) });
  const second = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([sample]) });

  assert.equal(first.body.results[0].status, 'accepted');
  assert.equal(second.status, 200);
  assert.equal(second.body.results[0].status, 'duplicate');
  assert.equal(second.body.results[0].serverSampleId, first.body.results[0].serverSampleId);
  assert.equal(env.state.samples.length, 1);
});

test('批量上传：超过 50 条 → 413 BATCH_TOO_LARGE', async () => {
  const { env } = await setup();
  const samples = [];
  for (let i = 0; i < 51; i += 1) {
    samples.push(await makeSample({ clientSampleId: `cs_${i}`, createdAt: `2026-12-20T08:02:${String(i).padStart(2, '0')}Z` }));
  }
  const res = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody(samples) });
  assert.equal(res.status, 413);
  assert.equal(res.body.code, 'BATCH_TOO_LARGE');
});

test('批量上传：缺必填字段 / 超长文本 → 422 VALIDATION_FAILED', async () => {
  const { env } = await setup();

  const missingFinal = await makeSample();
  delete missingFinal.final;
  const noFinal = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([missingFinal]) });
  assert.equal(noFinal.status, 422);
  assert.equal(noFinal.body.code, 'VALIDATION_FAILED');

  const tooLong = await makeSample({ rawInput: 'x'.repeat(2000), rawInputAvailable: true });
  const longRes = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([tooLong]) });
  assert.equal(longRes.status, 422);
  assert.equal(longRes.body.code, 'VALIDATION_FAILED');
});

test('批量上传：contentHash 与服务端重算不一致 → 422 CONTENT_HASH_MISMATCH', async () => {
  const { env } = await setup();
  const sample = await makeSample();
  sample.contentHash = 'f'.repeat(64);
  const res = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([sample]) });
  assert.equal(res.status, 422);
  assert.equal(res.body.code, 'CONTENT_HASH_MISMATCH');
});

test('隐私：夹带 sessionId → 422 PRIVACY_FIELD_VIOLATION', async () => {
  const { env } = await setup();
  const sample = await makeSample({ sessionId: 7 });
  const res = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([sample]) });
  assert.equal(res.status, 422);
  assert.equal(res.body.code, 'PRIVACY_FIELD_VIOLATION');
});

test('限流：withdraw 超过 30/分 → 429 + Retry-After', async () => {
  const { env } = await setup();
  const body = { schema: 'hamcheckin.training.withdraw/1', contentHashes: ['a'.repeat(64)] };
  let last;
  for (let i = 0; i < 31; i += 1) {
    last = await call(env, '/v1/samples:withdraw', { method: 'POST', body });
    if (last.status === 429) break;
  }
  assert.equal(last.status, 429);
  assert.equal(last.body.code, 'RATE_LIMITED');
  assert.ok(Number(last.res.headers.get('Retry-After')) >= 1);
  assert.ok(last.body.retryAfterSeconds >= 1);
});

test('撤回：令牌非法 → 401；只能撤自己的样本', async () => {
  const owner = await setup();
  const sample = await makeSample();
  const up = await call(owner.env, '/v1/samples:batch', { method: 'POST', body: batchBody([sample]) });
  const serverSampleId = up.body.results[0].serverSampleId;

  const badToken = await call(owner.env, '/v1/samples:withdraw', {
    method: 'POST',
    token: 'not-a-valid-token',
    body: { schema: 'hamcheckin.training.withdraw/1', serverSampleIds: [serverSampleId] },
  });
  assert.equal(badToken.status, 401);
  assert.equal(badToken.body.code, 'UNAUTHORIZED');

  // 另一个贡献者持有效令牌来撤：命中 0，且原样本状态不变
  const other = await setup(); // 独立 env，换令牌即可模拟他人
  const foreign = await call(owner.env, '/v1/samples:withdraw', {
    method: 'POST',
    token: OTHER_TOKEN,
    body: { schema: 'hamcheckin.training.withdraw/1', serverSampleIds: [serverSampleId] },
  });
  assert.equal(foreign.status, 401); // OTHER_TOKEN 在该 env 未注册

  const registered = await call(owner.env, '/v1/contributors:register', {
    method: 'POST',
    token: OTHER_TOKEN,
    body: REGISTER_BODY,
  });
  assert.equal(registered.status, 201);
  const foreign2 = await call(owner.env, '/v1/samples:withdraw', {
    method: 'POST',
    token: OTHER_TOKEN,
    body: { schema: 'hamcheckin.training.withdraw/1', serverSampleIds: [serverSampleId] },
  });
  assert.equal(foreign2.status, 200);
  assert.equal(foreign2.body.withdrawn, 0);
  assert.equal(foreign2.body.unknown, 1);
  assert.equal(owner.env.state.samples[0].status, 'pending');
  assert.ok(other.env);

  const own = await call(owner.env, '/v1/samples:withdraw', {
    method: 'POST',
    body: { schema: 'hamcheckin.training.withdraw/1', serverSampleIds: [serverSampleId] },
  });
  assert.equal(own.body.withdrawn, 1);
  assert.equal(owner.env.state.samples[0].status, 'withdrawn');
});

test('我的贡献：按状态分布返回计数', async () => {
  const { env } = await setup();
  const sample = await makeSample();
  await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([sample]) });

  const me = await call(env, '/v1/contributors/me');
  assert.equal(me.status, 200);
  assert.match(me.body.contributorId, /^c_/);
  assert.equal(me.body.state, 'active');
  assert.equal(me.body.stats.uploaded, 1);
  assert.equal(me.body.stats.pending, 1);
  assert.equal(me.body.publicCallsign, false);
});

test('管理端：无/错 ADMIN_TOKEN → 401；未配置 ADMIN_TOKEN 同样拒绝', async () => {
  const { env } = await setup();
  const anon = await call(env, '/v1/admin/samples', { token: '' });
  assert.equal(anon.status, 401);

  const wrong = await call(env, '/v1/admin/samples', { token: 'wrong-admin-token' });
  assert.equal(wrong.status, 401);

  const noSecret = await call(makeEnv({ ADMIN_TOKEN: '' }), '/v1/admin/samples', { token: ADMIN });
  assert.equal(noSecret.status, 401);
  assert.equal(noSecret.body.code, 'UNAUTHORIZED');

  const good = await call(env, '/v1/admin/samples', { token: ADMIN });
  assert.equal(good.status, 200);
  assert.equal(good.body.items.length, 0);
});

test('管理端审核：approve 后状态变 accepted，reject 记录理由与时间', async () => {
  const { env } = await setup();
  const sample = await makeSample();
  const up = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([sample]) });
  const id = up.body.results[0].serverSampleId;

  const pending = await call(env, '/v1/admin/samples?state=pending&limit=10', { token: ADMIN });
  assert.equal(pending.body.items.length, 1);
  assert.equal(pending.body.items[0].serverSampleId, id);
  assert.equal(pending.body.items[0].contributorCallsign, 'BG4XXX');

  const approve = await call(env, `/v1/admin/samples/${id}:review`, {
    method: 'POST',
    token: ADMIN,
    body: { decision: 'approve', reason: '' },
  });
  assert.equal(approve.status, 200);
  assert.equal(approve.body.status, 'accepted');
  assert.equal(env.state.samples[0].status, 'accepted');
  assert.ok(env.state.samples[0].reviewed_at.endsWith('Z'));

  const me = await call(env, '/v1/contributors/me');
  assert.equal(me.body.stats.accepted, 1);
  assert.equal(me.body.stats.pending, 0);

  const second = await makeSample({ createdAt: '2026-12-20T09:10:00Z' });
  const up2 = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([second]) });
  const id2 = up2.body.results[0].serverSampleId;
  const reject = await call(env, `/v1/admin/samples/${id2}:review`, {
    method: 'POST',
    token: ADMIN,
    body: { decision: 'reject', reason: '重复呼号' },
  });
  assert.equal(reject.body.status, 'rejected');
  assert.equal(env.state.samples[1].review_reason, '重复呼号');

  // 被驳回后客户端重传同 hash → sampled_out（契约 §5）
  const again = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([second]) });
  assert.equal(again.body.results[0].status, 'sampled_out');
});

test('管理端封禁后该贡献者上传 → 403 CONTRIBUTOR_BLOCKED', async () => {
  const { env, contributorId } = await setup();
  const block = await call(env, `/v1/admin/contributors/${contributorId}:block`, {
    method: 'POST',
    token: ADMIN,
    body: { reason: '滥用' },
  });
  assert.equal(block.status, 200);
  assert.equal(block.body.state, 'blocked');

  const sample = await makeSample();
  const res = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([sample]) });
  assert.equal(res.status, 403);
  assert.equal(res.body.code, 'CONTRIBUTOR_BLOCKED');
});

test('协议层错误：415 / 400 / 404', async () => {
  const { env } = await setup();

  const wrongType = await call(env, '/v1/samples:batch', {
    method: 'POST',
    body: batchBody([]),
    contentType: 'text/plain',
  });
  assert.equal(wrongType.status, 415);
  assert.equal(wrongType.body.code, 'UNSUPPORTED_MEDIA_TYPE');

  const badJson = await worker.fetch(
    new Request(`${ENDPOINT}/v1/samples:batch`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${TOKEN}`, 'Content-Type': 'application/json', 'CF-Connecting-IP': '203.0.113.7' },
      body: '{"schema":',
    }),
    env,
  );
  assert.equal(badJson.status, 400);
  assert.equal((await badJson.json()).code, 'INVALID_JSON');

  const missing = await call(env, '/v1/nope');
  assert.equal(missing.status, 404);
  assert.equal(missing.body.code, 'NOT_FOUND');
});

test('错误体一律带 schema 与 requestId，且不含堆栈', async () => {
  const env = makeEnv();
  const res = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([]), token: 'x'.repeat(40) });
  assert.equal(res.body.schema, 'hamcheckin.error/1');
  assert.match(res.body.requestId, /^[0-9a-f-]{36}$/);
  assert.ok(!JSON.stringify(res.body).includes('at '), '错误体不得包含堆栈帧');
});

// ---------------------------------------------------------------- 复审补充用例

const WITHDRAW = (extra) => ({ schema: 'hamcheckin.training.withdraw/1', ...extra });

async function sampleWith(mutate) {
  const sample = await makeSample();
  mutate(sample);
  sample.contentHash = await computeContentHash(sample);
  return sample;
}

// 直接构造「窗口已满」的初始状态，避免刷 120 次请求（SQL 与 src/ratelimit.js 中的 upsert 同形）。
async function seedLimit(env, { bucket, subject, count, limit, windowMs = 60_000, nowMs = Date.now() }) {
  await env.DB.prepare(
    `INSERT INTO rate_limits (bucket, subject, window, count) VALUES (?, ?, ?, ?)
     ON CONFLICT (bucket, subject, window) DO UPDATE SET count = count + excluded.count
     WHERE rate_limits.count + excluded.count <= ?
     RETURNING count`,
  ).bind(bucket, subject, windowKey(nowMs, windowMs), count, limit).first();
}

test('限流（单元）：被拒的那一次不增加计数行', async () => {
  const { DB, state } = createFakeD1();
  const opts = { bucket: 'probe', subject: 's1', limit: 2, windowMs: 60_000 };
  assert.equal((await hit(DB, opts)).allowed, true);
  assert.equal((await hit(DB, opts)).allowed, true);
  assert.equal((await hit(DB, opts)).allowed, false);
  assert.equal(state.rate_limits[0].count, 2, '第 3 次被拒后计数仍应为 2');
  // amount 本身就超过 limit：连插入都不做
  const fresh = createFakeD1();
  assert.equal((await hit(fresh.DB, { ...opts, amount: 5 })).allowed, false);
  assert.equal(fresh.state.rate_limits.length, 0);
});

test('限流：按 IP 的批次桶超限 → 429，不写样本、IP 桶计数不变', async () => {
  const { env } = await setup();
  const subject = await hashSalted('203.0.113.7', 'test-salt');
  await seedLimit(env, { bucket: 'batchIp', subject, count: 120, limit: 120 });
  const res = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([await makeSample()]) });
  assert.equal(res.status, 429);
  assert.equal(res.body.code, 'RATE_LIMITED');
  assert.ok(Number(res.res.headers.get('Retry-After')) >= 1);
  assert.equal(env.state.samples.length, 0);
  const row = env.state.rate_limits.find((r) => r.bucket === 'batchIp' && r.subject === subject);
  assert.equal(row.count, 120, '被拒的请求不得让 IP 桶从 120 变成 121');
});

test('限流：全局日预算超限 → 429（换 token 也绕不过）', async () => {
  const { env } = await setup();
  await seedLimit(env, { bucket: 'globalDay', subject: 'global', count: 19_999, limit: 20_000, windowMs: 86_400_000 });
  const body = batchBody([
    await makeSample({ clientSampleId: 'cs_g1' }),
    await makeSample({ clientSampleId: 'cs_g2', createdAt: '2026-12-20T08:03:00Z' }),
  ]);
  const res = await call(env, '/v1/samples:batch', { method: 'POST', body });
  assert.equal(res.status, 429);
  assert.equal(env.state.samples.length, 0);
  assert.equal(env.state.rate_limits.find((r) => r.bucket === 'globalDay').count, 19_999);
});

test('隐私兜底：rawInput / note / unmatched 里的 PII → 422，且不回显原文', async () => {
  const { env } = await setup();
  const cases = {
    手机号: (s) => { s.rawInput = 'BG4XXX 张三 13812345678'; },
    身份证: (s) => { s.rawInput = 'BG4XXX 320102199001011234'; },
    邮箱: (s) => { s.unmatched = ['bg4xxx@example.com']; },
    QQ号: (s) => { s.noteOrigin = 'manual'; s.final.note = '联系 qq:12345678'; },
  };
  for (const [label, mutate] of Object.entries(cases)) {
    const res = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([await sampleWith(mutate)]) });
    assert.equal(res.status, 422, `${label} 应被拒`);
    assert.equal(res.body.code, 'PRIVACY_FIELD_VIOLATION', `${label} 的错误码`);
    assert.ok(!JSON.stringify(res.body).includes('13812345678'), '错误体不得回显 PII 原文');
    assert.ok(!JSON.stringify(res.body).includes('bg4xxx@example.com'), '错误体不得回显 PII 原文');
  }
  assert.equal(env.state.samples.length, 0, 'PII 命中的批次不得部分入库');
});

test('去重：别人的样本 id 不回给上传者（置空）', async () => {
  const { env } = await setup();
  const sample = await makeSample();
  const first = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([sample]) });
  assert.match(first.body.results[0].serverSampleId, /^s_/);

  const otherToken = 'C'.repeat(43);
  const reg = await call(env, '/v1/contributors:register', {
    method: 'POST',
    token: otherToken,
    body: REGISTER_BODY,
  });
  assert.equal(reg.status, 201);
  const dup = await call(env, '/v1/samples:batch', { method: 'POST', token: otherToken, body: batchBody([sample]) });
  assert.equal(dup.status, 200);
  assert.equal(dup.body.results[0].status, 'duplicate');
  assert.equal(dup.body.results[0].serverSampleId, '', '跨贡献者命中时不得泄漏 serverSampleId');
});

test('撤回：unknown 逐项判定（重复项不重复计数，已撤回不算 unknown）', async () => {
  const { env } = await setup();
  const up = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([await makeSample()]) });
  const id = up.body.results[0].serverSampleId;
  const unknownHash = 'e'.repeat(64);
  const body = WITHDRAW({ serverSampleIds: [id, id], contentHashes: [unknownHash, unknownHash] });

  const res = await call(env, '/v1/samples:withdraw', { method: 'POST', body });
  assert.equal(res.body.withdrawn, 1);
  assert.equal(res.body.unknown, 1, '重复的 id 不能把 unknown 撑成 2');

  const again = await call(env, '/v1/samples:withdraw', { method: 'POST', body });
  assert.equal(again.body.withdrawn, 0, '已撤回的不会再算一次');
  assert.equal(again.body.unknown, 1);
});

test('注册：重复注册会更新呼号与署名（先匿名后补呼号能生效）', async () => {
  const env = makeEnv();
  await call(env, '/v1/contributors:register', { method: 'POST', body: REGISTER_BODY });
  const second = await call(env, '/v1/contributors:register', {
    method: 'POST',
    body: { ...REGISTER_BODY, callsign: 'BG4XYZ', publicCallsign: true },
  });
  assert.equal(second.status, 200);
  assert.equal(env.state.contributors[0].callsign, 'BG4XYZ');
  assert.equal(env.state.contributors[0].public_callsign, 1);
});

test('校验：parsed.note 非空 / createdAt 越界 / 缺 confirmedAt → 422 VALIDATION_FAILED', async () => {
  const { env } = await setup();
  const cases = {
    'parsed.note 非空': await sampleWith((s) => { s.parsed.note = { value: '老张' }; }),
    'createdAt 越界': await makeSample({ createdAt: '1999-01-01T00:00:00Z' }),
    '缺 confirmedAt': await makeSample({ confirmedAt: '' }),
  };
  for (const [label, sample] of Object.entries(cases)) {
    const res = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody([sample]) });
    assert.equal(res.status, 422, label);
    assert.equal(res.body.code, 'VALIDATION_FAILED', label);
  }
});

test('配置：cron 已声明，scheduled 会清掉过期窗口且保留新鲜窗口', async () => {
  const toml = await readFile(new URL('../wrangler.toml', import.meta.url), 'utf8');
  assert.match(toml, /\[triggers\]/, 'wrangler.toml 必须声明 cron 触发器');
  assert.match(toml, /crons\s*=\s*\["/, 'crons 列表不能为空');
  assert.equal(typeof worker.scheduled, 'function', 'Worker 必须导出 scheduled 处理器');

  const { env } = await setup();
  const stale = windowKey(Date.parse('2026-01-01T00:00:00Z'), 60_000);
  await seedLimit(env, { bucket: 'me', subject: 'old', count: 1, limit: 10, windowMs: 60_000, nowMs: Date.parse('2026-01-01T00:00:00Z') });
  await seedLimit(env, { bucket: 'me', subject: 'new', count: 1, limit: 10 });
  const freshWindow = windowKey(Date.now(), 60_000);
  assert.ok(env.state.rate_limits.some((r) => r.window === stale));

  await worker.scheduled({}, env);
  assert.ok(!env.state.rate_limits.some((r) => r.window === stale), '3 天前的窗口应被清掉');
  assert.ok(env.state.rate_limits.some((r) => r.window === freshWindow), '当前窗口必须保留');
});

test('满批 50 条：D1 往返 ≤ 9 次、写入行数符合配额模型', async () => {
  const { env } = await setup();
  const samples = [];
  for (let i = 0; i < 50; i += 1) {
    samples.push(await makeSample({
      clientSampleId: `cs_${i}`,
      createdAt: `2026-12-20T07:${String(i).padStart(2, '0')}:00Z`,
    }));
  }
  const before = {
    single: env.stats.singleExecutions,
    batches: env.stats.batches,
    rows: env.stats.rowsWritten,
  };
  const res = await call(env, '/v1/samples:batch', { method: 'POST', body: batchBody(samples) });
  assert.equal(res.status, 200);
  assert.equal(res.body.results.filter((r) => r.status === 'accepted').length, 50);

  const roundTrips = (env.stats.singleExecutions - before.single) + (env.stats.batches - before.batches);
  const rows = env.stats.rowsWritten - before.rows;
  console.log(`# 满批 50 条：D1 往返 ${roundTrips} 次，写入 ${rows} 行，批内语句 ${env.stats.preparedInBatch} 条`);
  assert.ok(roundTrips <= 9, `D1 往返 ${roundTrips} 次（预期 ≤ 9）`);
  assert.equal(rows, 55, '50 样本 + 4 个限流桶 + 1 行 last_seen');
});

// ---------------------------------------------------------------- 匿名使用统计（0002_usage.sql）

const USAGE_PING = (extra) => ({
  schema: 'hamcheckin.usage.ping/1',
  installId: '11111111-1111-4111-8111-111111111111',
  version: '1.0.25',
  platform: 'win-x64',
  ...extra,
});

const DAY_MS = 24 * 60 * 60 * 1000;
const dayAgo = (n) => dayKey(Date.now() - n * DAY_MS);
const isoAgo = (n) => new Date(Date.now() - n * DAY_MS).toISOString().replace(/\.\d{3}Z$/, 'Z');

test('匿名使用统计：无 body / 坏 schema / 坏 installId / 超长或非法 version、platform → 校验错误', async () => {
  const env = makeEnv();

  const noContentType = await call(env, '/v1/usage:ping', { method: 'POST', body: USAGE_PING(), contentType: 'text/plain' });
  assert.equal(noContentType.status, 415);
  assert.equal(noContentType.body.code, 'UNSUPPORTED_MEDIA_TYPE');

  const emptyBody = await worker.fetch(
    new Request(`${ENDPOINT}/v1/usage:ping`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '203.0.113.7' },
    }),
    env,
  );
  assert.equal(emptyBody.status, 400);
  assert.equal((await emptyBody.json()).code, 'INVALID_JSON');

  const cases = [
    ['坏 schema', USAGE_PING({ schema: 'hamcheckin.usage.ping/2' }), 422, 'UNSUPPORTED_SCHEMA'],
    ['缺 schema', { installId: USAGE_PING().installId, version: '1.0.25' }, 422, 'UNSUPPORTED_SCHEMA'],
    ['坏 installId', USAGE_PING({ installId: 'not-a-uuid' }), 422, 'VALIDATION_FAILED'],
    ['大写 installId', USAGE_PING({ installId: 'AAAAAAAA-AAAA-4AAA-8AAA-AAAAAAAAAAAA' }), 422, 'VALIDATION_FAILED'],
    ['缺 installId', USAGE_PING({ installId: undefined }), 422, 'VALIDATION_FAILED'],
    ['超长版本', USAGE_PING({ version: '1'.repeat(33) }), 422, 'VALIDATION_FAILED'],
    ['缺版本', USAGE_PING({ version: undefined }), 422, 'VALIDATION_FAILED'],
    ['空版本', USAGE_PING({ version: '' }), 422, 'VALIDATION_FAILED'],
    ['版本带空格', USAGE_PING({ version: '1.0 25' }), 422, 'VALIDATION_FAILED'],
    ['版本含控制字符', USAGE_PING({ version: '1.0\n25' }), 422, 'VALIDATION_FAILED'],
    ['版本非 ASCII', USAGE_PING({ version: '版本1.0' }), 422, 'VALIDATION_FAILED'],
    ['版本以符号开头', USAGE_PING({ version: '.1.0' }), 422, 'VALIDATION_FAILED'],
    ['平台大写', USAGE_PING({ platform: 'WIN-x64' }), 422, 'VALIDATION_FAILED'],
    ['平台带空格', USAGE_PING({ platform: 'win x64' }), 422, 'VALIDATION_FAILED'],
    ['平台非 ASCII', USAGE_PING({ platform: '视窗' }), 422, 'VALIDATION_FAILED'],
    ['平台以连字符开头', USAGE_PING({ platform: '-win-x64' }), 422, 'VALIDATION_FAILED'],
    ['平台超长', USAGE_PING({ platform: 'a'.repeat(33) }), 422, 'VALIDATION_FAILED'],
  ];
  for (const [label, body, status, code] of cases) {
    const res = await call(env, '/v1/usage:ping', { method: 'POST', body });
    assert.equal(res.status, status, label);
    assert.equal(res.body.code, code, label);
  }
  assert.equal(env.state.usage_installs.length, 0, '校验失败不得写入统计表');
  assert.equal(env.state.usage_daily.length, 0, '校验失败不得写入统计表');
});

test('匿名使用统计：version/platform 合法字符集通过（含 + 构建元数据、缺省 platform）', async () => {
  const env = makeEnv();
  const idA = '11111111-1111-4111-8111-111111111111';
  const idB = '22222222-2222-4222-8222-222222222222';

  const build = await call(env, '/v1/usage:ping', { method: 'POST', body: USAGE_PING({ installId: idA, version: '1.0.25+abc123', platform: 'win-x64' }) });
  assert.equal(build.status, 200);
  assert.equal(env.state.usage_installs[0].last_version, '1.0.25+abc123');
  assert.equal(env.state.usage_installs[0].last_platform, 'win-x64');

  const noPlatform = await call(env, '/v1/usage:ping', { method: 'POST', body: USAGE_PING({ installId: idB, version: 'v2.0.0-rc.1', platform: undefined }) });
  assert.equal(noPlatform.status, 200);
  assert.equal(env.state.usage_installs[1].last_version, 'v2.0.0-rc.1');
  assert.equal(env.state.usage_installs[1].last_platform, '', '缺省 platform 落库为空串');
});

test('匿名使用统计：同日重复上报只算 1 台；不同 installId 各算 1 台；不落原始 installId/IP', async () => {
  const env = makeEnv();
  const idA = '11111111-1111-4111-8111-111111111111';
  const idB = '22222222-2222-4222-8222-222222222222';

  const first = await call(env, '/v1/usage:ping', { method: 'POST', body: USAGE_PING({ installId: idA }) });
  assert.equal(first.status, 200);
  assert.deepEqual(first.body, { schema: 'hamcheckin.usage.ping/1', status: 'ok' });

  const again = await call(env, '/v1/usage:ping', { method: 'POST', body: USAGE_PING({ installId: idA, version: '1.0.26' }) });
  assert.equal(again.status, 200);
  assert.equal(env.state.usage_installs.length, 1);
  assert.equal(env.state.usage_daily.length, 1);
  assert.equal(env.state.usage_installs[0].last_version, '1.0.26', 'last_version 取最近一次上报');
  assert.equal(env.state.usage_daily[0].day, dayKey(Date.now()));
  assert.equal(env.state.usage_daily[0].version, '1.0.25', 'daily 保留当日首次上报的版本');

  const persisted = JSON.stringify([env.state.usage_installs, env.state.usage_daily]);
  assert.ok(!persisted.includes(idA), 'installId 原文不得落库');
  assert.ok(!persisted.includes('203.0.113.7'), 'IP 原文不得落库');
  assert.equal(env.state.usage_installs[0].install_hash.length, 32);
  assert.equal(env.state.usage_installs[0].install_hash, await hashSalted(idA, 'test-salt'));

  const second = await call(env, '/v1/usage:ping', { method: 'POST', body: USAGE_PING({ installId: idB }) });
  assert.equal(second.status, 200);
  assert.equal(env.state.usage_installs.length, 2);
  assert.equal(env.state.usage_daily.length, 2);
});

test('匿名使用统计：非法方法 405；缺 RATE_LIMIT_SALT 与 register 一样 503', async () => {
  const env = makeEnv();
  const get = await call(env, '/v1/usage:ping', { method: 'GET' });
  assert.equal(get.status, 405);
  assert.equal(get.body.code, 'METHOD_NOT_ALLOWED');

  const noSalt = await call(makeEnv({ RATE_LIMIT_SALT: '' }), '/v1/usage:ping', { method: 'POST', body: USAGE_PING() });
  assert.equal(noSalt.status, 503);
  assert.equal(noSalt.body.code, 'BACKEND_UNAVAILABLE');
});

test('匿名使用统计：usagePing 超过 60/时 → 429，不写任何统计行', async () => {
  const env = makeEnv();
  const subject = await hashSalted('203.0.113.7', 'test-salt');
  await seedLimit(env, { bucket: 'usagePing', subject, count: 60, limit: 60, windowMs: 3_600_000 });
  const res = await call(env, '/v1/usage:ping', { method: 'POST', body: USAGE_PING() });
  assert.equal(res.status, 429);
  assert.equal(res.body.code, 'RATE_LIMITED');
  assert.ok(Number(res.res.headers.get('Retry-After')) >= 1);
  assert.equal(env.state.usage_installs.length, 0);
  assert.equal(env.state.usage_daily.length, 0);
});

test('管理端使用统计：无/错 ADMIN_TOKEN → 401', async () => {
  const env = makeEnv();
  const anon = await call(env, '/v1/admin/usage', { token: '' });
  assert.equal(anon.status, 401);
  assert.equal(anon.body.code, 'UNAUTHORIZED');

  const wrong = await call(env, '/v1/admin/usage', { token: 'wrong-admin-token' });
  assert.equal(wrong.status, 401);

  const noSecret = await call(makeEnv({ ADMIN_TOKEN: '' }), '/v1/admin/usage', { token: ADMIN });
  assert.equal(noSecret.status, 401);

  const post = await call(env, '/v1/admin/usage', { method: 'POST', token: ADMIN });
  assert.equal(post.status, 405);
  assert.equal(post.body.code, 'METHOD_NOT_ALLOWED');
});

test('管理端使用统计：totalInstalls / activeToday / active7d / active30d / daily / versions 精确断言', async () => {
  const env = makeEnv();
  const idA = '11111111-1111-4111-8111-111111111111';
  const idB = '22222222-2222-4222-8222-222222222222';
  const idC = '33333333-3333-4333-8333-333333333333';
  const idD = '44444444-4444-4444-8444-444444444444';
  const idE = '55555555-5555-4555-8555-555555555555';

  // A、B 经真实接口上报（今天）；C/D/E 直接构造历史行——接口只写「今天」，跨天历史只能种数据。
  await call(env, '/v1/usage:ping', { method: 'POST', body: USAGE_PING({ installId: idA, version: '1.0.25' }) });
  await call(env, '/v1/usage:ping', { method: 'POST', body: USAGE_PING({ installId: idB, version: '1.0.25' }) });
  const seed = async (installId, version, offsets) => {
    const hash = await hashSalted(installId, 'test-salt');
    env.state.usage_installs.push({
      install_hash: hash,
      first_seen_at: isoAgo(Math.max(...offsets)),
      last_seen_at: isoAgo(Math.min(...offsets)),
      last_version: version,
      last_platform: 'win-x64',
    });
    for (const offset of offsets) {
      env.state.usage_daily.push({ day: dayAgo(offset), install_hash: hash, version });
    }
  };
  await seed(idC, '1.0.23', [3, 10]);
  await seed(idD, '1.0.22', [8]);
  await seed(idE, '1.0.21', [40]);

  const res = await call(env, '/v1/admin/usage', { token: ADMIN });
  assert.equal(res.status, 200);
  assert.equal(res.body.schema, 'hamcheckin.usage.stats/1');
  assert.match(res.body.generatedAt, /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/);
  assert.equal(res.body.totalInstalls, 5);
  assert.equal(res.body.activeToday, 2);
  assert.equal(res.body.active7d, 3);
  assert.equal(res.body.active30d, 4);
  // daily 按 day 升序、只列有记录的日期（不补 0）
  assert.deepEqual(res.body.daily, [
    { day: dayAgo(10), users: 1 },
    { day: dayAgo(8), users: 1 },
    { day: dayAgo(3), users: 1 },
    { day: dayAgo(0), users: 2 },
  ]);
  // versions = 最近 30 天活跃安装（A/B/C/D）按 last_version 分组，users 降序、version 升序
  assert.deepEqual(res.body.versions, [
    { version: '1.0.25', users: 2 },
    { version: '1.0.22', users: 1 },
    { version: '1.0.23', users: 1 },
  ]);

  const text = JSON.stringify(res.body);
  for (const id of [idA, idB, idC, idD, idE]) assert.ok(!text.includes(id), '响应不得含原始 installId');
  assert.ok(!text.includes('203.0.113.7'), '响应不得含 IP');
  assert.ok(!text.includes(await hashSalted(idA, 'test-salt')), '响应不得含 install_hash');

  // ?days=7：daily/versions 只看最近 7 天；activeToday/7d/30d 口径固定不受影响
  const week = await call(env, '/v1/admin/usage?days=7', { token: ADMIN });
  assert.equal(week.status, 200);
  assert.deepEqual(week.body.daily, [
    { day: dayAgo(3), users: 1 },
    { day: dayAgo(0), users: 2 },
  ]);
  assert.equal(week.body.activeToday, 2);
  assert.equal(week.body.active7d, 3);
  assert.equal(week.body.active30d, 4);
  assert.deepEqual(week.body.versions, [
    { version: '1.0.25', users: 2 },
    { version: '1.0.23', users: 1 },
  ]);

  // days 越界夹到 90：40 天前的 E 进入 daily/versions
  const wide = await call(env, '/v1/admin/usage?days=999', { token: ADMIN });
  assert.equal(wide.body.daily.length, 5);
  assert.equal(wide.body.daily[0].day, dayAgo(40));
  assert.deepEqual(wide.body.versions, [
    { version: '1.0.25', users: 2 },
    { version: '1.0.21', users: 1 },
    { version: '1.0.22', users: 1 },
    { version: '1.0.23', users: 1 },
  ]);

  // ?days 非数字 / 非有限值回落 30；0 / 负数夹到 1（只看今天）
  const nonNumeric = await call(env, '/v1/admin/usage?days=abc', { token: ADMIN });
  assert.equal(nonNumeric.status, 200);
  assert.deepEqual(nonNumeric.body.daily, res.body.daily);
  assert.deepEqual(nonNumeric.body.versions, res.body.versions);

  const infinite = await call(env, '/v1/admin/usage?days=Infinity', { token: ADMIN });
  assert.equal(infinite.status, 200);
  assert.deepEqual(infinite.body.daily, res.body.daily);
  assert.deepEqual(infinite.body.versions, res.body.versions);

  for (const rawDays of ['0', '-5', '1']) {
    const clamped = await call(env, `/v1/admin/usage?days=${rawDays}`, { token: ADMIN });
    assert.equal(clamped.status, 200, `days=${rawDays}`);
    assert.deepEqual(clamped.body.daily, [{ day: dayAgo(0), users: 2 }], `days=${rawDays}`);
    assert.deepEqual(clamped.body.versions, [{ version: '1.0.25', users: 2 }], `days=${rawDays}`);
  }
});

test('配置：cron 清理 365 天前的使用统计、保留期内保留；清理失败会让 scheduled 抛出', async () => {
  const env = makeEnv();
  const freshHash = await hashSalted('11111111-1111-4111-8111-111111111111', 'test-salt');
  const staleHash = await hashSalted('22222222-2222-4222-8222-222222222222', 'test-salt');
  env.state.usage_installs.push(
    { install_hash: freshHash, first_seen_at: isoAgo(364), last_seen_at: isoAgo(1), last_version: '1.0.25', last_platform: 'win-x64' },
    { install_hash: staleHash, first_seen_at: isoAgo(400), last_seen_at: isoAgo(366), last_version: '1.0.0', last_platform: 'win-x64' },
  );
  env.state.usage_daily.push(
    { day: dayAgo(0), install_hash: freshHash, version: '1.0.25' },
    { day: dayAgo(364), install_hash: freshHash, version: '1.0.24' },
    { day: dayAgo(365), install_hash: freshHash, version: '1.0.23' }, // 恰在边界（day < 今天-365天 为假）应保留
    { day: dayAgo(366), install_hash: staleHash, version: '1.0.0' },
    { day: dayAgo(400), install_hash: staleHash, version: '1.0.0' },
  );

  await worker.scheduled({}, env);
  assert.deepEqual(env.state.usage_installs.map((r) => r.install_hash), [freshHash]);
  assert.deepEqual(env.state.usage_daily.map((r) => r.day).sort(), [dayAgo(365), dayAgo(364), dayAgo(0)].sort());

  const failing = makeEnv();
  const realPrepare = failing.DB.prepare.bind(failing.DB);
  failing.DB = {
    prepare(sql) {
      if (/usage_daily/.test(sql)) throw new Error('usage cleanup boom');
      return realPrepare(sql);
    },
  };
  await assert.rejects(() => worker.scheduled({}, failing), /usage cleanup boom/);
});

