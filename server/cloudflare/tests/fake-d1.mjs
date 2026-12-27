// 极简假 D1：只为 src/index.js 里实际发出的那条 SQL 形状服务。
// 故意不做通用 SQL 解析——遇到不认识（或改签名后漂移）的语句直接抛错，
// 这样「服务端 SQL 变了但测试没跟上」会让测试变红，而不是静默通过。
// 另外统计 calls（prepare 次数 = D1 往返）/ statements / rowsWritten，供配额模型取证。

export function createFakeD1() {
  const state = { contributors: [], samples: [], rate_limits: [], usage_installs: [], usage_daily: [] };
  // D1 往返次数 = 单条执行次数 + batch 调用次数（这才是免费套餐「每 invocation 查询数」的真实口径）。
  const stats = { singleExecutions: 0, batches: 0, rowsWritten: 0, preparedInBatch: 0, inBatch: false };
  return { DB: createDb(state, stats), state, stats };
}

const UNIQUE_COLUMNS = {
  contributors: ['contributor_id', 'token_hash'],
  samples: ['server_sample_id', 'content_hash'],
  rate_limits: ['bucket', 'subject', 'window'],
};

function createDb(state, stats) {
  return {
    prepare(sql) {
      const bound = (args) => ({
        first: async () => execute(state, stats, sql, args),
        all: async () => execute(state, stats, sql, args),
        run: async () => execute(state, stats, sql, args),
        _run: async () => execute(state, stats, sql, args),
      });
      const stmt = bound([]);
      stmt.bind = (...args) => bound(args);
      return stmt;
    },
    // D1 的 db.batch：一次往返内顺序执行，遇到错误整体失败（这里不模拟回滚，测试只关心调用数）。
    async batch(statements) {
      stats.batches += 1;
      stats.preparedInBatch += statements.length;
      stats.inBatch = true;
      try {
        const results = [];
        for (const statement of statements) results.push(await statement._run());
        return results;
      } finally {
        stats.inBatch = false;
      }
    },
  };
}

function uniqueError(table, column) {
  const message = `D1_ERROR: UNIQUE constraint failed: ${table}.${column}`;
  const err = new Error(message);
  err.cause = { code: 'SQLITE_CONSTRAINT_UNIQUE', message: `UNIQUE constraint failed: ${table}.${column}` };
  return err;
}

function execute(state, stats, sql, binds) {
  if (!stats.inBatch) stats.singleExecutions += 1;
  const s = String(sql).replace(/\s+/g, ' ').trim();

  if (/^SELECT 1 AS ok$/i.test(s)) return { ok: 1 };

  // ---- 限流 upsert：条件自增（超限时整条不写、RETURNING 无行）
  if (/^INSERT INTO rate_limits /i.test(s)) {
    const [bucket, subject, window, amount, limit] = binds;
    const row = state.rate_limits.find(
      (r) => r.bucket === bucket && r.subject === subject && r.window === window,
    );
    if (!row) {
      state.rate_limits.push({ bucket, subject, window, count: amount });
      stats.rowsWritten += 1;
      return { count: amount };
    }
    if (row.count + amount > limit) return null; // 与 SQL 的 DO UPDATE ... WHERE 同义：不写、不返回
    row.count += amount;
    stats.rowsWritten += 1;
    return { count: row.count };
  }

  if (/^DELETE FROM rate_limits WHERE window < \?$/i.test(s)) {
    const before = state.rate_limits.length;
    state.rate_limits = state.rate_limits.filter((r) => r.window >= binds[0]);
    const changes = before - state.rate_limits.length;
    stats.rowsWritten += changes;
    return { meta: { changes } };
  }

  // ---- 匿名使用统计（0002_usage.sql）
  if (/^INSERT INTO usage_installs \(install_hash, first_seen_at, last_seen_at, last_version, last_platform\) VALUES \(\?, \?, \?, \?, \?\) ON CONFLICT \(install_hash\) DO UPDATE SET last_seen_at = excluded\.last_seen_at, last_version = excluded\.last_version, last_platform = excluded\.last_platform$/i.test(s)) {
    const [install_hash, first_seen_at, last_seen_at, last_version, last_platform] = binds;
    const row = state.usage_installs.find((r) => r.install_hash === install_hash);
    if (row) {
      row.last_seen_at = last_seen_at;
      row.last_version = last_version;
      row.last_platform = last_platform;
    } else {
      state.usage_installs.push({ install_hash, first_seen_at, last_seen_at, last_version, last_platform });
    }
    stats.rowsWritten += 1;
    return { meta: { changes: 1 } };
  }
  if (/^INSERT INTO usage_daily \(day, install_hash, version\) VALUES \(\?, \?, \?\) ON CONFLICT \(day, install_hash\) DO NOTHING$/i.test(s)) {
    const [day, install_hash, version] = binds;
    if (state.usage_daily.some((r) => r.day === day && r.install_hash === install_hash)) {
      return { meta: { changes: 0 } };
    }
    state.usage_daily.push({ day, install_hash, version });
    stats.rowsWritten += 1;
    return { meta: { changes: 1 } };
  }
  if (/^SELECT COUNT\(\*\) AS n FROM usage_installs$/i.test(s)) {
    return { n: state.usage_installs.length };
  }
  if (/^SELECT day, COUNT\(\*\) AS users FROM usage_daily WHERE day >= \? GROUP BY day ORDER BY day ASC$/i.test(s)) {
    const counts = new Map();
    for (const row of state.usage_daily) {
      if (row.day < binds[0]) continue;
      counts.set(row.day, (counts.get(row.day) ?? 0) + 1);
    }
    return {
      results: [...counts]
        .map(([day, users]) => ({ day, users }))
        .sort((a, b) => (a.day < b.day ? -1 : a.day > b.day ? 1 : 0)),
    };
  }
  if (/^SELECT COUNT\(DISTINCT install_hash\) AS n FROM usage_daily WHERE day >= \?$/i.test(s)) {
    const active = new Set(state.usage_daily.filter((r) => r.day >= binds[0]).map((r) => r.install_hash));
    return { n: active.size };
  }
  if (/^SELECT i\.last_version AS version, COUNT\(\*\) AS users FROM usage_installs i JOIN \(SELECT DISTINCT install_hash FROM usage_daily WHERE day >= \?\) d ON d\.install_hash = i\.install_hash GROUP BY i\.last_version ORDER BY users DESC, version ASC$/i.test(s)) {
    const active = new Set(state.usage_daily.filter((r) => r.day >= binds[0]).map((r) => r.install_hash));
    const counts = new Map();
    for (const row of state.usage_installs) {
      if (!active.has(row.install_hash)) continue;
      counts.set(row.last_version, (counts.get(row.last_version) ?? 0) + 1);
    }
    return {
      results: [...counts]
        .map(([version, users]) => ({ version, users }))
        .sort((a, b) => b.users - a.users || (a.version < b.version ? -1 : a.version > b.version ? 1 : 0)),
    };
  }
  if (/^DELETE FROM usage_daily WHERE day < \?$/i.test(s)) {
    const before = state.usage_daily.length;
    state.usage_daily = state.usage_daily.filter((r) => r.day >= binds[0]);
    const changes = before - state.usage_daily.length;
    stats.rowsWritten += changes;
    return { meta: { changes } };
  }
  if (/^DELETE FROM usage_installs WHERE last_seen_at < \?$/i.test(s)) {
    const before = state.usage_installs.length;
    state.usage_installs = state.usage_installs.filter((r) => r.last_seen_at >= binds[0]);
    const changes = before - state.usage_installs.length;
    stats.rowsWritten += changes;
    return { meta: { changes } };
  }

  // ---- contributors
  if (/^SELECT contributor_id, created_at FROM contributors WHERE token_hash = \?$/i.test(s)) {
    return state.contributors.find((c) => c.token_hash === binds[0]) ?? null;
  }
  if (/^SELECT contributor_id, state, public_callsign FROM contributors WHERE token_hash = \?$/i.test(s)) {
    return state.contributors.find((c) => c.token_hash === binds[0]) ?? null;
  }
  if (/^INSERT INTO contributors /i.test(s)) {
    const row = buildInsert(state, stats, 'contributors', s, binds);
    state.contributors.push(row);
    stats.rowsWritten += 1;
    return { meta: { changes: 1 } };
  }
  if (/^UPDATE contributors SET last_seen_at = \?, client_version = \?, callsign = \?, public_callsign = \?, consent_version = \? WHERE contributor_id = \?$/i.test(s)) {
    const row = state.contributors.find((c) => c.contributor_id === binds[5]);
    if (!row) return { meta: { changes: 0 } };
    row.last_seen_at = binds[0];
    row.client_version = binds[1];
    row.callsign = binds[2];
    row.public_callsign = binds[3];
    row.consent_version = binds[4];
    stats.rowsWritten += 1;
    return { meta: { changes: 1 } };
  }
  if (/^UPDATE contributors SET last_seen_at = \? WHERE contributor_id = \?$/i.test(s)) {
    const row = state.contributors.find((c) => c.contributor_id === binds[1]);
    if (!row) return { meta: { changes: 0 } };
    row.last_seen_at = binds[0];
    stats.rowsWritten += 1;
    return { meta: { changes: 1 } };
  }
  if (/^UPDATE contributors SET state = 'blocked', blocked_at = \?, blocked_reason = \? WHERE contributor_id = \?$/i.test(s)) {
    const row = state.contributors.find((c) => c.contributor_id === binds[2]);
    if (!row) return { meta: { changes: 0 } };
    row.state = 'blocked';
    row.blocked_at = binds[0];
    row.blocked_reason = binds[1];
    stats.rowsWritten += 1;
    return { meta: { changes: 1 } };
  }

  // ---- samples：预取（IN 列表）
  if (/^SELECT server_sample_id, status, contributor_id, content_hash FROM samples WHERE content_hash IN \(/i.test(s)) {
    const keys = new Set(binds);
    return {
      results: state.samples
        .filter((x) => keys.has(x.content_hash))
        .map((x) => ({
          server_sample_id: x.server_sample_id,
          status: x.status,
          contributor_id: x.contributor_id,
          content_hash: x.content_hash,
        })),
    };
  }
  if (/^SELECT status, COUNT\(\*\) AS n FROM samples WHERE contributor_id = \? GROUP BY status$/i.test(s)) {
    const counts = new Map();
    for (const x of state.samples) {
      if (x.contributor_id !== binds[0]) continue;
      counts.set(x.status, (counts.get(x.status) ?? 0) + 1);
    }
    return { results: [...counts].map(([status, n]) => ({ status, n })) };
  }
  if (/^INSERT INTO samples /i.test(s)) {
    const row = buildInsert(state, stats, 'samples', s, binds);
    state.samples.push(row);
    stats.rowsWritten += 1;
    return { meta: { changes: 1 } };
  }
  // ---- samples：撤回时的存在性查询与改标
  const ownStatus = /^SELECT (server_sample_id|content_hash) AS key, status FROM samples WHERE contributor_id = \? AND \1 IN \(/i.exec(s);
  if (ownStatus) {
    const column = ownStatus[1];
    const keys = new Set(binds.slice(1));
    return {
      results: state.samples
        .filter((x) => x.contributor_id === binds[0] && keys.has(x[column]))
        .map((x) => ({ key: x[column], status: x.status })),
    };
  }
  const withdraw = /^UPDATE samples SET status = 'withdrawn' WHERE contributor_id = \? AND status <> 'withdrawn' AND (server_sample_id|content_hash) IN \(/i.exec(s);
  if (withdraw) {
    const column = withdraw[1];
    const keys = new Set(binds.slice(1));
    let changes = 0;
    for (const row of state.samples) {
      if (row.contributor_id !== binds[0] || row.status === 'withdrawn') continue;
      if (!keys.has(row[column])) continue;
      row.status = 'withdrawn';
      changes += 1;
    }
    stats.rowsWritten += changes;
    return { meta: { changes } };
  }
  if (/^UPDATE samples SET status = \?, reviewed_at = \?, review_reason = \?, reviewed_by = 'admin' WHERE server_sample_id = \? AND status <> 'withdrawn'$/i.test(s)) {
    const row = state.samples.find((x) => x.server_sample_id === binds[3]);
    if (!row || row.status === 'withdrawn') return { meta: { changes: 0 } };
    row.status = binds[0];
    row.reviewed_at = binds[1];
    row.review_reason = binds[2];
    row.reviewed_by = 'admin';
    stats.rowsWritten += 1;
    return { meta: { changes: 1 } };
  }
  if (/^SELECT s\.server_sample_id, .*FROM samples s JOIN contributors c /i.test(s)) {
    const rows = state.samples
      .filter((x) => x.status === binds[0])
      .sort((a, b) => String(a.received_at).localeCompare(String(b.received_at)))
      .slice(0, binds[1])
      .map((x) => {
        const c = state.contributors.find((y) => y.contributor_id === x.contributor_id) ?? {};
        return { ...x, contributor_callsign: c.callsign ?? '', public_callsign: c.public_callsign ?? 0 };
      });
    return { results: rows };
  }

  throw new Error(`fake D1: 未实现的 SQL -> ${s}`);
}

// INSERT INTO t (a, b, c) VALUES (?, 'x', ?) —— 只支持 ? 绑定与字符串字面量。
function buildInsert(state, stats, table, sql, binds) {
  const parsed = new RegExp(`^INSERT INTO ${table} \\(([^)]+)\\) VALUES \\((.+)\\)$`, 'i').exec(sql);
  if (!parsed) throw new Error(`fake D1: 无法解析 INSERT -> ${sql}`);
  const columns = parsed[1].split(',').map((c) => c.trim());
  const tokens = splitValues(parsed[2]);
  let bindIndex = 0;
  const row = {};
  columns.forEach((column, i) => {
    const token = tokens[i];
    row[column] = token === '?' ? binds[bindIndex++] : unquote(token);
  });
  for (const column of UNIQUE_COLUMNS[table]) {
    if (state[table].some((existing) => existing[column] === row[column])) throw uniqueError(table, column);
  }
  return row;
}

function splitValues(text) {
  const out = [];
  let current = '';
  let quoted = false;
  for (const ch of text) {
    if (ch === "'") quoted = !quoted;
    if (ch === ',' && !quoted) {
      out.push(current.trim());
      current = '';
      continue;
    }
    current += ch;
  }
  out.push(current.trim());
  return out;
}

function unquote(token) {
  if (token.startsWith("'") && token.endsWith("'")) return token.slice(1, -1).replace(/''/g, "'");
  const n = Number(token);
  return Number.isNaN(n) ? token : n;
}

