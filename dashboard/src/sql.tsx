// Minimal SQL tokenizer for display highlighting. Not a parser, just enough
// to make keywords, strings, numbers, and parameters scannable.

import type { SqlQueryEntry } from './types';

const KEYWORDS = new Set([
  'select', 'from', 'where', 'insert', 'into', 'values', 'update', 'set',
  'delete', 'join', 'inner', 'left', 'right', 'outer', 'cross', 'on', 'as',
  'and', 'or', 'not', 'null', 'is', 'in', 'exists', 'between', 'like',
  'order', 'group', 'by', 'having', 'limit', 'offset', 'distinct', 'union',
  'all', 'case', 'when', 'then', 'else', 'end', 'create', 'table', 'index',
  'drop', 'alter', 'primary', 'key', 'foreign', 'references', 'constraint',
  'returning', 'with', 'asc', 'desc', 'top', 'count', 'sum', 'avg', 'min', 'max',
  'pragma', 'begin', 'commit', 'rollback', 'transaction', 'autoincrement',
]);

const TOKEN = /('(?:[^']|'')*')|(@\w+|\$\d+|\?)|(\b\d+(?:\.\d+)?\b)|(\b[a-zA-Z_]\w*\b)|(\s+|.)/g;

export function highlightSql(sql: string): React.ReactNode[] {
  const out: React.ReactNode[] = [];
  let m: RegExpExecArray | null;
  let i = 0;
  TOKEN.lastIndex = 0;
  while ((m = TOKEN.exec(sql)) !== null) {
    const [, str, param, num, word, rest] = m;
    if (str) out.push(<span key={i} className="sql-str">{str}</span>);
    else if (param) out.push(<span key={i} className="sql-param">{param}</span>);
    else if (num) out.push(<span key={i} className="sql-num">{num}</span>);
    else if (word) {
      out.push(
        KEYWORDS.has(word.toLowerCase())
          ? <span key={i} className="sql-kw">{word}</span>
          : word
      );
    } else out.push(rest);
    i++;
  }
  return out;
}

// Grouping key: literals and parameters become ?, comments and extra whitespace go,
// and an IN list of only values becomes one ?, so a query run in a loop lands on one
// row however many ids each run passed. One pass, so a quote or paren inside a
// string can't throw the IN collapse off.
// A [ followed by a digit, quote or minus is a Postgres subscript or array, not a
// SQL Server name, and names stop at 128 characters so a stray [ can't rescan the
// rest of a long query.
const SHAPE = /(--[^\r\n]*|\/\*[\s\S]*?(?:\*\/|$))|([Ee]'(?:[^'\\]|''|\\[\s\S])*'|[NnBbXx]?'(?:[^']|'')*'|\$([A-Za-z_]\w*)?\$[\s\S]*?\$\3\$)|("(?:[^"]|"")*"|\[(?![\d'-])(?:[^\]\r\n]|\]\]){0,128}\]|`[^`]*`|@@\w+)|(@\w+|(?<![:\w]):[A-Za-z_]\w*|\$\w+|\?|\b0x[0-9A-Fa-f]+\b|\b\d+(?:\.\d+)?(?:[eE][+-]?\d+)?\b)|([A-Za-z_][\w$#]*)|(\s+)|([\s\S])/g;

export function sqlShape(sql: string): string {
  const toks: string[] = [];
  const gap: boolean[] = [];
  let sp = false;
  let m: RegExpExecArray | null;
  SHAPE.lastIndex = 0;
  while ((m = SHAPE.exec(sql)) !== null) {
    if (m[1] || m[7]) { sp = true; continue; }
    const val = !!(m[2] || m[5]);
    // a minus right after an operator or bracket is the value's sign, so -1 and 1 match
    const n = toks.length;
    if (val && toks[n - 1] === '-' && (n === 1 || '(,=<>+-*/'.includes(toks[n - 2]))) {
      toks.pop();
      sp = gap.pop()!;
    }
    toks.push(val ? '?' : m[0]);
    gap.push(sp && toks.length > 1);
    sp = false;
  }
  let out = '';
  for (let i = 0; i < toks.length; i++) {
    out += (gap[i] ? ' ' : '') + toks[i];
    if (!/^in$/i.test(toks[i]) || toks[i + 1] !== '(') continue;
    let j = i + 2;
    while (toks[j] === '?' && toks[j + 1] === ',') j += 2;
    if (toks[j] !== '?' || toks[j + 1] !== ')') continue;
    out += ' (?)';
    i = j + 1;
  }
  return out;
}

export interface SqlGroup {
  shape: string;
  queries: SqlQueryEntry[];
  ms: number;
}

export function groupSql(queries: SqlQueryEntry[]): SqlGroup[] {
  const by = new Map<string, SqlGroup>();
  for (const q of queries) {
    const shape = sqlShape(q.query);
    let g = by.get(shape);
    if (!g) by.set(shape, (g = { shape, queries: [], ms: 0 }));
    g.queries.push(q);
    g.ms += q.durationMs ?? q.executionTimeMs;
  }
  return [...by.values()].sort((a, b) => b.queries.length - a.queries.length || b.ms - a.ms);
}
