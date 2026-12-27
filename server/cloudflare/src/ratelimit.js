// 限流：D1 计数表 + 主键点查。免费套餐友好（每次请求 1 条主键读写，无全表扫描）。
// 契约 §4 的限额 + 复审补充的两道闸：
//   batch     60/分/令牌     —— 单个贡献者死循环重试
//   batchIp  120/分/IP       —— 换 token 轮换绕不过去（同一台机器/出口）
//   globalDay 20000 样本/天   —— 全局单行预算，防止大量 IP 把写入额度打爆
//   usagePing 60/时/IP        —— 匿名使用统计上报（无鉴权，按 IP 哈希限流）
// 被拒绝的请求不写行：判断与自增在同一条 upsert 里，条件是「加完仍不超限」。
import { toHex } from './crypto.js';

const MINUTE = 60 * 1000;
const HOUR = 60 * MINUTE;
const DAY = 24 * HOUR;

export const LIMITS = {
  register: { limit: 5, windowMs: HOUR },
  batch: { limit: 60, windowMs: MINUTE },
  batchIp: { limit: 120, windowMs: MINUTE },
  batchSamples: { limit: 500, windowMs: HOUR },
  globalDay: { limit: 20000, windowMs: DAY },
  me: { limit: 120, windowMs: MINUTE },
  withdraw: { limit: 30, windowMs: MINUTE },
  admin: { limit: 300, windowMs: MINUTE },
  usagePing: { limit: 60, windowMs: HOUR },
};

// 窗口标识（UTC，定宽以便按字符串比较）：日 20261220 / 时 20261220T08 / 分 20261220T0805。
// 导出以便测试精确构造「窗口已满」的初始状态，不必靠刷 120 次请求。
export function windowKey(nowMs, windowMs) {
  const iso = new Date(nowMs).toISOString();
  if (windowMs >= DAY) return iso.slice(0, 10).replace(/-/g, '');
  if (windowMs >= HOUR) return iso.slice(0, 13).replace(/[-:]/g, '');
  return iso.slice(0, 16).replace(/[-:]/g, '');
}

// 过期清理的游标：任何窗口都以 YYYYMMDD 开头，所以「日钥匙」既能挡住同日的分钟桶，也能比出更早的日子。
export function dayKey(nowMs) {
  return windowKey(nowMs, DAY);
}

export function retryAfterSeconds(nowMs, windowMs) {
  const windowStart = Math.floor(nowMs / windowMs) * windowMs;
  return Math.max(1, Math.ceil((windowStart + windowMs - nowMs) / 1000));
}

/**
 * 记一次并判断是否超限，**一条语句**完成「判断 + 自增」：
 * 冲突时只有当「count + amount <= limit」才执行 UPDATE，否则整条 upsert 不写、RETURNING 无行。
 * 因此 429 请求不会增加行数（复审 Major 1）。
 * @returns {{allowed: boolean, count: number|null, remaining: number, retryAfterSeconds: number}}
 */
export async function hit(db, { bucket, subject, limit, windowMs, amount = 1, now = Date.now() }) {
  const retryAfter = retryAfterSeconds(now, windowMs);
  // amount 本身就超限（例如剩下 10 额度却要交 50 条）：直接拒，连插入都不做。
  if (amount > limit) return { allowed: false, count: null, remaining: 0, retryAfterSeconds: retryAfter };

  const row = await db
    .prepare(
      `INSERT INTO rate_limits (bucket, subject, window, count) VALUES (?, ?, ?, ?)
       ON CONFLICT (bucket, subject, window) DO UPDATE SET count = count + excluded.count
       WHERE rate_limits.count + excluded.count <= ?
       RETURNING count`,
    )
    .bind(bucket, subject, windowKey(now, windowMs), amount, limit)
    .first();

  const count = row?.count ?? null;
  return {
    allowed: count !== null,
    count,
    remaining: limit - (count ?? limit),
    retryAfterSeconds: retryAfter,
  };
}

/**
 * 加盐哈希的唯一实现：HMAC-SHA256(salt, text) 取前 32 位十六进制。
 * IP 限流与匿名使用统计的 installId 共用它，两者都不以明文落库。
 * salt 来自 secret RATE_LIMIT_SALT；缺失时调用方必须拒绝服务，而不是退化成无盐哈希
 * （IPv4 空间只有 2^32，无盐 SHA-256 等于明文可逆）。
 */
export async function hashSalted(text, salt) {
  const key = await crypto.subtle.importKey(
    'raw',
    new TextEncoder().encode(salt),
    { name: 'HMAC', hash: 'SHA-256' },
    false,
    ['sign'],
  );
  const sig = await crypto.subtle.sign('HMAC', key, new TextEncoder().encode(text));
  return toHex(sig).slice(0, 32);
}
