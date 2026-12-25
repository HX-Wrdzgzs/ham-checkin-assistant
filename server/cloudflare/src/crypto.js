// SHA-256 / 定长比较的唯一实现。Worker、校验层、限流层都从这里取，避免同一算法有三份。

export function toHex(bytes) {
  return [...new Uint8Array(bytes)].map((b) => b.toString(16).padStart(2, '0')).join('');
}

export async function sha256Hex(text) {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text));
  return toHex(digest);
}

// 贡献者令牌只以 SHA-256 形式落库（契约 §4：服务端只存 SHA-256(token)）。
export function tokenHash(token) {
  return sha256Hex(token);
}

// 定长比较：两边先各自 SHA-256，摘要长度恒为 32 字节，比较循环不泄漏长度与位置。
export async function constantTimeEquals(a, b) {
  const [x, y] = await Promise.all([
    crypto.subtle.digest('SHA-256', new TextEncoder().encode(a)),
    crypto.subtle.digest('SHA-256', new TextEncoder().encode(b)),
  ]);
  const left = new Uint8Array(x);
  const right = new Uint8Array(y);
  let diff = 0;
  for (let i = 0; i < left.length; i += 1) diff |= left[i] ^ right[i];
  return diff === 0;
}
