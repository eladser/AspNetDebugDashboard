import { describe, expect, it } from 'vitest';
import { groupSql, sqlShape } from './sql';
import type { SqlQueryEntry } from './types';

const same = (a: string, b: string) => expect(sqlShape(a)).toBe(sqlShape(b));
const differ = (a: string, b: string) => expect(sqlShape(a)).not.toBe(sqlShape(b));

describe('sqlShape', () => {
  it('replaces literals and parameters', () => {
    expect(sqlShape("SELECT * FROM t WHERE id = 42 AND name = 'bo''b' AND x = @p0"))
      .toBe('SELECT * FROM t WHERE id = ? AND name = ? AND x = ?');
  });

  it('handles every parameter style', () => {
    expect(sqlShape('a = @id AND b = :name AND c = $1 AND d = ?')).toBe('a = ? AND b = ? AND c = ? AND d = ?');
  });

  it('collapses IN lists of any length', () => {
    same('WHERE id IN (@p0, @p1, @p2)', 'WHERE id IN (@p0, @p1, @p2, @p3)');
    same('WHERE id IN (1, 2)', 'WHERE id IN (@ids1, @ids2, @ids3, @ids3)');
    expect(sqlShape("WHERE id NOT IN ('a)b', 'c,d')")).toBe('WHERE id NOT IN (?)');
  });

  it('leaves subqueries in IN alone', () => {
    expect(sqlShape('WHERE id IN (SELECT value FROM json_each(@__ids_0))'))
      .toBe('WHERE id IN (SELECT value FROM json_each(?))');
  });

  it('keeps identifiers, including quoted ones and names with digits', () => {
    differ('SELECT "a" FROM t', 'SELECT "b" FROM t');
    expect(sqlShape('SELECT [t1].[Name], `x` FROM t AS t1')).toBe('SELECT [t1].[Name], `x` FROM t AS t1');
  });

  it('ignores comments and whitespace', () => {
    same('-- GetUser\nSELECT 1\n  FROM t /* hint */ WHERE a = 2', 'SELECT 5 FROM t WHERE a = 9');
    same("SELECT '--not a comment' FROM t", "SELECT 'x' FROM t");
  });

  it('keeps casts and system variables', () => {
    expect(sqlShape('SELECT id::int, @@ROWCOUNT')).toBe('SELECT id::int, @@ROWCOUNT');
  });

  it('folds a sign into the value but keeps subtraction', () => {
    same('WHERE x = -1', 'WHERE x = 1');
    same('WHERE id IN (-1, 2)', 'WHERE id IN (3)');
    expect(sqlShape('SELECT a - 1, a-b FROM t')).toBe('SELECT a - ?, a-b FROM t');
  });

  it('tells Postgres subscripts from SQL Server names', () => {
    same('SELECT tags[1] FROM t', 'SELECT tags[2] FROM t');
    expect(sqlShape('SELECT [a]]b], [Order Details] FROM t')).toBe('SELECT [a]]b], [Order Details] FROM t');
  });

  it('spaces a collapsed IN list the same way either way', () => {
    same('WHERE id IN(1,2)', 'WHERE id IN (3)');
  });

  it('replaces SQLite $name parameters', () => {
    same('WHERE id = $id', 'WHERE id = @id');
  });

  it('stays linear on unterminated brackets and comments', () => {
    const t = performance.now();
    sqlShape('[ a '.repeat(20000) + '/* a '.repeat(20000));
    expect(performance.now() - t).toBeLessThan(1000);
  });

  it('treats prefixed, escaped and dollar-quoted strings as literals', () => {
    expect(sqlShape("SELECT N'é', E'it\\'s', $$a'b$$, $fn$x$fn$, 0x1F, 1.5e3")).toBe('SELECT ?, ?, ?, ?, ?, ?');
  });
});

const q = (query: string, ms: number) => ({ id: query + ms, query, executionTimeMs: ms, durationMs: ms }) as SqlQueryEntry;

describe('groupSql', () => {
  it('groups by shape, most runs first, then most time', () => {
    const g = groupSql([
      q('SELECT a FROM t WHERE id = 1', 1),
      q('SELECT b', 9),
      q('SELECT a FROM t WHERE id = 2', 2),
      q('SELECT c', 20),
    ]);
    expect(g.map((x) => [x.shape, x.queries.length, x.ms])).toEqual([
      ['SELECT a FROM t WHERE id = ?', 2, 3],
      ['SELECT c', 1, 20],
      ['SELECT b', 1, 9],
    ]);
  });
});
