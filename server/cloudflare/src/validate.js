// 纯函数校验 / 规范化层 —— 不依赖 Workers 运行时，也不触碰 D1，可被 node --test 直接 import。
// 契约：§4 上传 API（批量体、错误码）、§6 隐私白名单。
import { sha256Hex } from './crypto.js';

export const SAMPLE_SCHEMA = 'hamcheckin.training.sample/1';
export const BATCH_SCHEMA = 'hamcheckin.training.batch/1';
export const CONTRIBUTOR_SCHEMA = 'hamcheckin.training.contributor/1';
export const WITHDRAW_SCHEMA = 'hamcheckin.training.withdraw/1';
export const USAGE_PING_SCHEMA = 'hamcheckin.usage.ping/1';

// 契约 §4：单请求上限 50 条 / 256 KiB。
export const MAX_BATCH_SAMPLES = 50;
export const MAX_BODY_BYTES = 256 * 1024;
export const MAX_WITHDRAW_IDS = 100;

const MAX_FIELD_CHARS = 256;
const MAX_NOTE_CHARS = 120; // 契约 §6：备注强制打码且截断 120 字符
const MAX_RAW_INPUT_CHARS = 1024;
const MAX_TOKEN_CHARS = 64;
const MAX_TOKENS = 64;
const MAX_EDITS = 20;
const MAX_CALLSIGN_CHARS = 16;

export const FIELD_ORDER = ['callsign', 'qth', 'device', 'antenna', 'power', 'signal', 'note'];
const ORIGINS = ['rule', 'manual', 'new'];
const INPUT_CHANNELS = ['keyboard', 'speech', 'import'];
const NOTE_ORIGINS = ['none', 'unmatched', 'manual'];

// 契约 §6「永不外传」的键名。命中即 422 PRIVACY_FIELD_VIOLATION，
// 其余未知键忽略（向前兼容：新版客户端多发一个无害字段不应整批失败）。
const FORBIDDEN_KEYS = new Set([
  'sessionid', 'session_id', 'sessionname', 'session_name', 'sessionnamehash', 'session_name_hash',
  'checkinid', 'checkin_id', 'checkins', 'sequenceno', 'sequence_no',
  'workbookpath', 'workbook_path', 'sheettitle', 'dbpath', 'db_path', 'databasepath', 'database_path',
  'apppaths', 'app_paths', 'installpath', 'install_path',
  'token', 'contributortoken', 'contributor_token', 'admin_token', 'admintoken',
  'machinename', 'machine_name', 'username', 'osversion', 'os_version',
  'stack', 'stacktrace', 'stack_trace', 'trace', 'logs', 'logpath', 'log_path',
  'field_edit_audit', 'parsed_json', 'final_json',
]);

// 时间区间：允许离线机器补传（回溯 10 年）与轻微时钟漂移（未来 7 天），其余一律视为脏数据。
const MAX_AGE_MS = 3650 * 24 * 60 * 60 * 1000;
const FUTURE_SKEW_MS = 7 * 24 * 60 * 60 * 1000;

// 契约 §6 的打码正则，服务端只用来**拒绝**（不改写，改写会破坏 contentHash 一致性）。
// 客户端仍应先打码；这里是兜底。正则里 qq/wx 的可选冒号会误伤形如 "WX-5000" 的型号，
// 这是契约原文口径，服务端保持与客户端同一规则。
const PII_PATTERNS = [
  { label: '手机号', re: /(?<!\d)1[3-9]\d{9}(?!\d)/ },
  { label: '身份证号', re: /(?<!\d)\d{17}[\dXx](?!\d)/ },
  { label: '邮箱', re: /[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/ },
  { label: 'QQ/微信号', re: /(?:qq|微信|vx|wx)[:：]?\s*[A-Za-z0-9_-]{5,20}/i },
];

export class ValidationError extends Error {
  constructor(code, message, status = 422) {
    super(message);
    this.name = 'ValidationError';
    this.code = code;
    this.status = status;
  }
}

const invalid = (message) => new ValidationError('VALIDATION_FAILED', message);

function requireObject(value, label) {
  if (!value || typeof value !== 'object' || Array.isArray(value)) throw invalid(`${label} 必须是对象`);
  return value;
}

function asString(value, label, max, { required = false } = {}) {
  if (value === undefined || value === null) {
    if (required) throw invalid(`${label} 不能为空`);
    return '';
  }
  if (typeof value !== 'string') throw invalid(`${label} 必须是字符串`);
  if (required && value === '') throw invalid(`${label} 不能为空`);
  if (value.length > max) throw invalid(`${label} 超过 ${max} 字符`);
  return value;
}

function asBool(value, label, fallback = false) {
  if (value === undefined || value === null) return fallback;
  if (typeof value !== 'boolean') throw invalid(`${label} 必须是布尔值`);
  return value;
}

function asEnum(value, label, allowed, fallback) {
  if (value === undefined || value === null) {
    if (fallback !== undefined) return fallback;
    throw invalid(`${label} 不能为空`);
  }
  if (typeof value !== 'string' || !allowed.includes(value)) {
    throw invalid(`${label} 必须是 ${allowed.join('|')} 之一`);
  }
  return value;
}

// 契约全篇时间一律 ISO-8601 UTC（...Z）。不接受本地时区偏移，避免客户端与服务端对时序理解不一致。
const ISO_UTC = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?Z$/;

function asIsoTime(value, label, { required = false } = {}) {
  const text = asString(value, label, 40, { required });
  if (text === '') return '';
  if (!ISO_UTC.test(text) || Number.isNaN(Date.parse(text))) {
    throw invalid(`${label} 必须是 ISO-8601 UTC 时间（形如 2026-12-20T08:02:11Z）`);
  }
  return text;
}

function asStringArray(value, label, maxItems, maxChars) {
  if (value === undefined || value === null) return [];
  if (!Array.isArray(value)) throw invalid(`${label} 必须是字符串数组`);
  if (value.length > maxItems) throw invalid(`${label} 超过 ${maxItems} 项`);
  return value.map((item, i) => asString(item, `${label}[${i}]`, maxChars, { required: true }));
}

function assertNoForbiddenKeys(obj, label) {
  for (const key of Object.keys(obj)) {
    if (FORBIDDEN_KEYS.has(key.toLowerCase())) {
      throw new ValidationError('PRIVACY_FIELD_VIOLATION', `${label}.${key} 属于禁止上传字段`);
    }
  }
}

// PII 兜底：只在 contentHash 重算之前检查并整批拒绝，绝不改写字段（改写会让哈希对不上）。
function assertNoPii(value, label) {
  if (!value) return;
  for (const { label: kind, re } of PII_PATTERNS) {
    if (re.test(value)) {
      // 错误体不回显命中的原文片段：它本身不能变成 PII 的搬运通道。
      throw new ValidationError('PRIVACY_FIELD_VIOLATION', `${label} 疑似包含${kind}，请先打码再上传`);
    }
  }
}

function assertTimeWindow(value, label, now) {
  if (!value) return;
  const at = Date.parse(value);
  if (at < now - MAX_AGE_MS) throw invalid(`${label} 早于允许的最早时间（${MAX_AGE_MS / 86400000} 天前）`);
  if (at > now + FUTURE_SKEW_MS) {
    throw invalid(`${label} 晚于允许的最晚时间（未来 ${FUTURE_SKEW_MS / 86400000} 天）`);
  }
}

// 契约 §4 去重哈希：lowercase_hex(SHA-256(parts.join("\u001F")))，故意不含 confidence 与 JSON 键序。
export async function computeContentHash(sample) {
  const f = sample.final;
  const parts = [
    SAMPLE_SCHEMA,
    sample.createdAt,
    sample.origin,
    sample.confirmed ? '1' : '0',
    sample.parserVersion,
    sample.rawInputAvailable ? '1' : '0',
    sample.rawInput,
    f.callsign,
    f.qth,
    f.device,
    f.antenna,
    f.power,
    f.signal,
    f.note,
  ];
  return sha256Hex(parts.join('\u001F'));
}

function normalizeParsedField(value, label) {
  const field = value === undefined || value === null ? {} : requireObject(value, label);
  const confidence = field.confidence === undefined || field.confidence === null ? 0 : field.confidence;
  if (typeof confidence !== 'number' || !Number.isFinite(confidence) || confidence < 0 || confidence > 1) {
    throw invalid(`${label}.confidence 必须是 0..1 的有限数`);
  }
  return {
    value: asString(field.value, `${label}.value`, MAX_FIELD_CHARS),
    source: asString(field.source, `${label}.source`, 32),
    confidence,
    raw: asString(field.raw, `${label}.raw`, MAX_FIELD_CHARS),
    candidates: asStringArray(field.candidates, `${label}.candidates`, 32, MAX_FIELD_CHARS),
  };
}

function normalizeParsed(value, label) {
  const parsed = value === undefined || value === null ? {} : requireObject(value, label);
  assertNoForbiddenKeys(parsed, label);
  const out = {};
  for (const name of FIELD_ORDER) out[name] = normalizeParsedField(parsed[name], `${label}.${name}`);
  return out;
}

function normalizeFinal(value, label) {
  if (value === undefined || value === null) throw invalid(`${label} 不能为空（contentHash 依赖 final 七个字段）`);
  const final = requireObject(value, label);
  assertNoForbiddenKeys(final, label);
  const out = {};
  for (const name of FIELD_ORDER) {
    const max = name === 'note' ? MAX_NOTE_CHARS : MAX_FIELD_CHARS;
    out[name] = asString(final[name], `${label}.${name}`, max);
  }
  return out;
}

// changedFields：逗号分隔、去重、固定字段序；未知字段名拒绝（否则训练侧无法解释）。
function normalizeChangedFields(value, label) {
  const text = asString(value, label, 128);
  if (text === '') return '';
  const seen = new Set();
  for (const part of text.split(',')) {
    const name = part.trim();
    if (name === '') continue;
    if (!FIELD_ORDER.includes(name)) throw invalid(`${label} 含未知字段名 ${name}`);
    seen.add(name);
  }
  return FIELD_ORDER.filter((name) => seen.has(name)).join(',');
}

function normalizeEdits(value, label) {
  if (value === undefined || value === null) return [];
  if (!Array.isArray(value)) throw invalid(`${label} 必须是数组`);
  if (value.length > MAX_EDITS) throw invalid(`${label} 超过 ${MAX_EDITS} 条`);
  return value.map((item, i) => {
    const editLabel = `${label}[${i}]`;
    const edit = requireObject(item, editLabel);
    assertNoForbiddenKeys(edit, editLabel);
    return {
      field: asEnum(edit.field, `${editLabel}.field`, FIELD_ORDER),
      oldValue: asString(edit.oldValue, `${editLabel}.oldValue`, MAX_FIELD_CHARS),
      newValue: asString(edit.newValue, `${editLabel}.newValue`, MAX_FIELD_CHARS),
      oldSource: asString(edit.oldSource, `${editLabel}.oldSource`, 32),
      newSource: asString(edit.newSource, `${editLabel}.newSource`, 32),
      appliedAt: asIsoTime(edit.appliedAt, `${editLabel}.appliedAt`, { required: true }),
    };
  });
}

async function normalizeSample(value, index, now) {
  const label = `samples[${index}]`;
  const raw = requireObject(value, label);
  if (raw.schema !== SAMPLE_SCHEMA) {
    throw new ValidationError('UNSUPPORTED_SCHEMA', `${label}.schema 必须是 ${SAMPLE_SCHEMA}`);
  }
  assertNoForbiddenKeys(raw, label);

  const clientSampleId = asString(raw.clientSampleId, `${label}.clientSampleId`, 64, { required: true });
  if (!/^[A-Za-z0-9_.:-]+$/.test(clientSampleId)) {
    throw invalid(`${label}.clientSampleId 只允许字母数字与 _ . : -`);
  }
  const contentHash = asString(raw.contentHash, `${label}.contentHash`, 64, { required: true }).toLowerCase();
  if (!/^[0-9a-f]{64}$/.test(contentHash)) throw invalid(`${label}.contentHash 必须是 64 位十六进制 SHA-256`);

  const sample = {
    clientSampleId,
    contentHash,
    createdAt: asIsoTime(raw.createdAt, `${label}.createdAt`, { required: true }),
    confirmed: asBool(raw.confirmed, `${label}.confirmed`),
    confirmedAt: asIsoTime(raw.confirmedAt, `${label}.confirmedAt`),
    origin: asEnum(raw.origin, `${label}.origin`, ORIGINS),
    inputChannel: asEnum(raw.inputChannel, `${label}.inputChannel`, INPUT_CHANNELS, 'keyboard'),
    parserVersion: asString(raw.parserVersion, `${label}.parserVersion`, MAX_TOKEN_CHARS),
    rawInputAvailable: asBool(raw.rawInputAvailable, `${label}.rawInputAvailable`),
    rawInput: asString(raw.rawInput, `${label}.rawInput`, MAX_RAW_INPUT_CHARS),
    tokens: asStringArray(raw.tokens, `${label}.tokens`, MAX_TOKENS, MAX_TOKEN_CHARS),
    unmatched: asStringArray(raw.unmatched, `${label}.unmatched`, MAX_TOKENS, MAX_TOKEN_CHARS),
    noteOrigin: asEnum(raw.noteOrigin, `${label}.noteOrigin`, NOTE_ORIGINS, 'none'),
    noteRedacted: asBool(raw.noteRedacted, `${label}.noteRedacted`),
    parsed: normalizeParsed(raw.parsed, `${label}.parsed`),
    final: normalizeFinal(raw.final, `${label}.final`),
    changedFields: normalizeChangedFields(raw.changedFields, `${label}.changedFields`),
    edits: normalizeEdits(raw.edits, `${label}.edits`),
  };

  // 契约 §5：只允许已确认样本上传；未确认样本不得当正确标签（§2）。
  if (!sample.confirmed) throw invalid(`${label}.confirmed 必须为 true（只接受已确认样本）`);
  if (sample.confirmedAt === '') throw invalid(`${label}.confirmedAt 不能为空（confirmed=true 时必须给出确认时间）`);
  // 契约 §2：规则引擎无 note 概念，parsed.note 恒为 ParseField.Empty；非空说明客户端串了字段。
  if (sample.parsed.note.value !== '') throw invalid(`${label}.parsed.note 必须为空（note 只存在于 final.note）`);
  // rawInputAvailable 是「原文是否存在」的唯一证据，必须与 rawInput 自洽（§2 / §6）。
  if (!sample.rawInputAvailable && sample.rawInput !== '') {
    throw invalid(`${label}.rawInputAvailable=false 时 rawInput 必须为空`);
  }
  if (sample.rawInputAvailable && sample.rawInput.trim() === '') {
    throw invalid(`${label}.rawInputAvailable=true 时 rawInput 不得为空白`);
  }
  // 时间区间：挡住 1970/2100 这类脏时间（排序、训练切分会因此错位）。
  assertTimeWindow(sample.createdAt, `${label}.createdAt`, now);
  assertTimeWindow(sample.confirmedAt, `${label}.confirmedAt`, now);
  // PII 兜底（契约 §6）：必须在下面重算 contentHash 之前，命中即拒、不改写。
  assertNoPii(sample.rawInput, `${label}.rawInput`);
  sample.unmatched.forEach((item, i) => assertNoPii(item, `${label}.unmatched[${i}]`));
  assertNoPii(sample.final.note, `${label}.final.note`);

  const recomputed = await computeContentHash(sample);
  if (recomputed !== sample.contentHash) {
    throw new ValidationError(
      'CONTENT_HASH_MISMATCH',
      `${label}.contentHash 与服务端按契约重算结果不一致（服务端 ${recomputed}）`,
    );
  }
  return sample;
}

function normalizeContributorBlock(value) {
  const raw = requireObject(value, 'contributor');
  assertNoForbiddenKeys(raw, 'contributor');
  const callsign = asString(raw.callsign, 'contributor.callsign', MAX_CALLSIGN_CHARS).trim();
  const consentVersion = asString(raw.consentVersion, 'contributor.consentVersion', 32);
  if (consentVersion === '') throw new ValidationError('CONSENT_REQUIRED', 'contributor.consentVersion 不能为空');
  // 契约 §6：无呼号不可能署名 → publicCallsign 强制回落 false。
  const publicCallsign = callsign === '' ? false : asBool(raw.publicCallsign, 'contributor.publicCallsign');
  return { callsign, publicCallsign, consentVersion };
}

export async function normalizeBatch(body, now = Date.now()) {
  const raw = requireObject(body, 'batch');
  if (raw.schema !== BATCH_SCHEMA) {
    throw new ValidationError('UNSUPPORTED_SCHEMA', `batch.schema 必须是 ${BATCH_SCHEMA}`);
  }
  assertNoForbiddenKeys(raw, 'batch');
  const clientVersion = asString(raw.clientVersion, 'batch.clientVersion', 32);
  const sentAt = asIsoTime(raw.sentAt, 'batch.sentAt');
  const contributor = normalizeContributorBlock(raw.contributor);

  if (!Array.isArray(raw.samples)) throw invalid('batch.samples 必须是数组');
  if (raw.samples.length === 0) throw invalid('batch.samples 不得为空');
  if (raw.samples.length > MAX_BATCH_SAMPLES) {
    throw new ValidationError('BATCH_TOO_LARGE', `单批最多 ${MAX_BATCH_SAMPLES} 条`, 413);
  }
  const samples = [];
  for (let i = 0; i < raw.samples.length; i += 1) samples.push(await normalizeSample(raw.samples[i], i, now));
  return { clientVersion, sentAt, contributor, samples };
}

export function normalizeRegister(body) {
  const raw = requireObject(body, 'register');
  if (raw.schema !== CONTRIBUTOR_SCHEMA) {
    throw new ValidationError('UNSUPPORTED_SCHEMA', `register.schema 必须是 ${CONTRIBUTOR_SCHEMA}`);
  }
  assertNoForbiddenKeys(raw, 'register');
  const callsign = asString(raw.callsign, 'register.callsign', MAX_CALLSIGN_CHARS).trim();
  const consentVersion = asString(raw.consentVersion, 'register.consentVersion', 32);
  if (consentVersion === '') throw new ValidationError('CONSENT_REQUIRED', 'register.consentVersion 不能为空');
  return {
    callsign,
    publicCallsign: callsign === '' ? false : asBool(raw.publicCallsign, 'register.publicCallsign'),
    consentVersion,
    clientVersion: asString(raw.clientVersion, 'register.clientVersion', 32),
  };
}

export function normalizeWithdraw(body) {
  const raw = requireObject(body, 'withdraw');
  if (raw.schema !== WITHDRAW_SCHEMA) {
    throw new ValidationError('UNSUPPORTED_SCHEMA', `withdraw.schema 必须是 ${WITHDRAW_SCHEMA}`);
  }
  assertNoForbiddenKeys(raw, 'withdraw');
  const serverSampleIds = asStringArray(raw.serverSampleIds, 'withdraw.serverSampleIds', MAX_WITHDRAW_IDS, 64);
  const contentHashes = asStringArray(raw.contentHashes, 'withdraw.contentHashes', MAX_WITHDRAW_IDS, 64)
    .map((h) => h.toLowerCase());
  for (const [i, id] of serverSampleIds.entries()) {
    if (!/^s_[0-9a-f]{12}$/.test(id)) throw invalid(`withdraw.serverSampleIds[${i}] 格式非法（应形如 s_0123456789ab）`);
  }
  for (const [i, hash] of contentHashes.entries()) {
    if (!/^[0-9a-f]{64}$/.test(hash)) throw invalid(`withdraw.contentHashes[${i}] 必须是 64 位十六进制`);
  }
  if (serverSampleIds.length === 0 && contentHashes.length === 0) {
    throw invalid('withdraw 至少要给出 serverSampleIds 或 contentHashes 之一');
  }
  return { serverSampleIds, contentHashes };
}

// 匿名使用统计上报：body 只有 schema / installId / version / platform，不含任何个人数据；
// 服务端落库的是 installId 的加盐哈希而非原文。installId 契约为小写 UUID v4（36 字符）。
const UUID_V4_LOWER = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;
// version/platform 会原样进管理端 versions 统计，只允许安全字符集，防止匿名客户端用空白/控制字符/非 ASCII 污染。
const USAGE_VERSION = /^[0-9A-Za-z][0-9A-Za-z._+-]{0,31}$/;
const USAGE_PLATFORM = /^[a-z0-9][a-z0-9-]{0,31}$/;

export function normalizeUsagePing(body) {
  const raw = requireObject(body, 'usagePing');
  if (raw.schema !== USAGE_PING_SCHEMA) {
    throw new ValidationError('UNSUPPORTED_SCHEMA', `usagePing.schema 必须是 ${USAGE_PING_SCHEMA}`);
  }
  const installId = asString(raw.installId, 'usagePing.installId', 36, { required: true });
  if (!UUID_V4_LOWER.test(installId)) throw invalid('usagePing.installId 必须是小写 UUID v4（36 字符）');
  const version = asString(raw.version, 'usagePing.version', 32, { required: true });
  if (!USAGE_VERSION.test(version)) throw invalid('usagePing.version 字符集非法（须以字母或数字开头，仅含字母/数字/._+-）');
  const platform = asString(raw.platform, 'usagePing.platform', 32);
  if (platform !== '' && !USAGE_PLATFORM.test(platform)) {
    throw invalid('usagePing.platform 字符集非法（须以小写字母或数字开头，仅含小写字母/数字/-）');
  }
  return { installId, version, platform };
}

export function normalizeReview(body) {
  const raw = requireObject(body, 'review');
  return {
    decision: asEnum(raw.decision, 'review.decision', ['approve', 'reject']),
    reason: asString(raw.reason, 'review.reason', 200),
  };
}

export function normalizeBlock(body) {
  const raw = body === undefined || body === null ? {} : requireObject(body, 'block');
  return { reason: asString(raw.reason, 'block.reason', 200) };
}
