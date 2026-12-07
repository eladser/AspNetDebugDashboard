import type { CacheEntry, RequestEntry, SqlQueryEntry } from './types';
import { fmtDuration } from './format';
import { groupSql, type SqlGroup } from './sql';

export type Lane = 'sql' | 'http' | 'cache' | 'log' | 'dump' | 'exception';
export type Interval = [number, number];

export interface Row {
  id: string;
  lane: Lane;
  offset: number;
  dur: number;
  label: string;
  title: string;
  warn: boolean;
  nPlusOne?: number;
}

export interface Breakdown {
  sqlMs: number;
  httpMs: number;
  appMs: number;
  totalMs: number;
  parallel: boolean;
}

const hasOff = (e: { startOffsetMs?: number | null }): e is { startOffsetMs: number } =>
  typeof e.startOffsetMs === 'number';

const cut = (s: string, n: number) => (s.length > n ? `${s.slice(0, n)}…` : s);
const clamp = (v: number, lo: number, hi: number) => Math.min(hi, Math.max(lo, v));

export function totalOf(r: RequestEntry): number {
  return r.durationMs ?? r.executionTimeMs ?? 0;
}

export function hasTimeline(r: RequestEntry): boolean {
  if (totalOf(r) <= 0) return false;
  return [r.sqlQueries, r.outgoingHttp, r.cacheOperations, r.logs, r.dumps].some((l) => (l ?? []).some(hasOff));
}

export function unionMs(intervals: Interval[]): number {
  const sorted = [...intervals].sort((a, b) => a[0] - b[0]);
  let sum = 0;
  let end = -Infinity;
  for (const [s, e] of sorted) {
    if (e <= end) continue;
    sum += e - Math.max(s, end);
    end = e;
  }
  return sum;
}

export function clampPct(offset: number, duration: number, total: number): { left: number; width: number } {
  if (total <= 0) return { left: 0, width: 0 };
  const s = clamp(offset, 0, total);
  const e = clamp(offset + duration, 0, total);
  return { left: (s * 100) / total, width: ((e - s) * 100) / total };
}

export function nPlusOneGroups(queries: SqlQueryEntry[]): SqlGroup[] {
  return groupSql(queries).filter((g) => g.queries.length >= 3);
}

function lanes(r: RequestEntry) {
  const total = totalOf(r);
  const iv = (e: { startOffsetMs?: number | null; durationMs?: number | null; executionTimeMs: number }): Interval[] => {
    if (!hasOff(e)) return [];
    const s = clamp(e.startOffsetMs, 0, total);
    return [[s, clamp(e.startOffsetMs + (e.durationMs ?? e.executionTimeMs), 0, total)]];
  };
  return {
    sql: (r.sqlQueries ?? []).flatMap(iv),
    http: (r.outgoingHttp ?? []).flatMap(iv),
  };
}

export function breakdown(r: RequestEntry): Breakdown {
  const totalMs = totalOf(r);
  const { sql, http } = lanes(r);
  const sqlMs = unionMs(sql);
  const httpMs = unionMs(http);
  const both = unionMs([...sql, ...http]);
  return {
    sqlMs,
    httpMs,
    appMs: Math.max(0, totalMs - both),
    totalMs,
    parallel: sqlMs + httpMs - both > 0.005,
  };
}

export function cacheResult(c: CacheEntry): string {
  if (c.error) return 'error';
  return c.hit === true ? 'hit' : c.hit === false ? 'miss' : '';
}

function excType(text: string): string {
  const m = /^[^:\r\n]+/.exec(text.trim());
  return m ? m[0] : 'Exception';
}

export function buildRows(r: RequestEntry): Row[] {
  const total = totalOf(r);
  const rows: Row[] = [];
  const groupOf = new Map<string, SqlGroup>();
  for (const g of nPlusOneGroups(r.sqlQueries ?? [])) for (const q of g.queries) groupOf.set(q.id, g);

  for (const q of r.sqlQueries ?? []) {
    if (!hasOff(q)) continue;
    const dur = q.durationMs ?? q.executionTimeMs;
    rows.push({
      id: q.id, lane: 'sql', offset: q.startOffsetMs, dur,
      label: cut(q.query.replace(/\s+/g, ' '), 80),
      title: cut(q.query, 200),
      warn: q.isSlowQuery || groupOf.has(q.id),
    });
  }
  for (const h of r.outgoingHttp ?? []) {
    if (!hasOff(h)) continue;
    const dur = h.durationMs ?? h.executionTimeMs;
    const st = h.statusCode ? String(h.statusCode) : 'failed';
    rows.push({
      id: h.id, lane: 'http', offset: h.startOffsetMs, dur,
      label: `${h.method} ${h.url}`,
      title: `${h.method} ${h.url} → ${st}\nDuration runs to the response headers, not the body`,
      warn: false,
    });
  }
  for (const c of r.cacheOperations ?? []) {
    if (!hasOff(c)) continue;
    const res = cacheResult(c);
    rows.push({
      id: c.id, lane: 'cache', offset: c.startOffsetMs, dur: c.durationMs ?? 0,
      label: `${c.operation} ${c.key}${res ? ` · ${res}` : ''}`,
      title: `${c.operation} ${cut(c.key, 200)}${res ? ` → ${res}` : ''}${c.error ? `\n${c.error}` : ''}`,
      warn: !!c.error,
    });
  }
  for (const l of r.logs ?? []) {
    if (!hasOff(l)) continue;
    rows.push({ id: l.id, lane: 'log', offset: l.startOffsetMs, dur: 0, label: l.level, title: cut(l.message, 200), warn: false });
  }
  for (const d of r.dumps ?? []) {
    if (!hasOff(d)) continue;
    const name = d.label ?? d.typeName;
    rows.push({ id: d.id, lane: 'dump', offset: d.startOffsetMs, dur: 0, label: name, title: name, warn: false });
  }

  rows.sort((a, b) => a.offset - b.offset);

  const seen = new Set<SqlGroup>();
  for (const row of rows) {
    const g = row.lane === 'sql' ? groupOf.get(row.id) : undefined;
    if (!g || seen.has(g)) continue;
    seen.add(g);
    row.nPlusOne = g.queries.length;
  }

  if (r.exception) {
    const t = excType(r.exception);
    rows.push({ id: 'exception', lane: 'exception', offset: total, dur: 0, label: t, title: t, warn: false });
  }
  return rows;
}

// fmtDuration shows anything under 1 ms as "<1 ms", so on a short request every tick
// and every lane total would read the same
export function fmtMs(ms: number): string {
  return ms < 10 ? `${+ms.toFixed(2)} ms` : fmtDuration(ms);
}

// Labels go on the roomier side of their bar, or inside a bar that's wider than the
// space on either side (an outgoing call that takes most of the request).
export function labelSide(left: number, width: number): 'left' | 'right' | 'in' {
  const right = 100 - left - width;
  if (width > Math.max(left, right)) return 'in';
  return left > right ? 'left' : 'right';
}

export function tickValues(total: number): number[] {
  if (total <= 0) return [0];
  let step = 1;
  for (let k = -3; k < 12; k++) {
    const p = 10 ** k;
    const c = [1, 2, 2.5, 5].map((m) => m * p).find((s) => Math.floor(total / s) + 1 <= 6);
    if (c) { step = c; break; }
  }
  const out: number[] = [];
  for (let i = 0; i * step <= total; i++) out.push(Math.round(i * step * 1000) / 1000);
  return out;
}
