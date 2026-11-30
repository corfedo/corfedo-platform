import { describe, expect, it } from 'vitest';
import { FileTokens } from '../../../lib/syntax/roleTokens';
import { Text } from '@codemirror/state';
import { syntaxMarks } from './syntaxMarks';
import { ancestorsOf, codeSearch, extendLines, forgeFileUrl, layeredLines, parentOf, parseLines } from './url';

const sha = 'a'.repeat(40);

describe('code browser URL state', () => {
  it('keeps full commit SHAs, ordered line ranges and symbol ordinals, and drops anything else', () => {
    expect(codeSearch({ commit: sha.toUpperCase(), lines: '58-40', symbol: '3' })).toEqual({ commit: sha, lines: '40-58', symbol: '3' });
    expect(codeSearch({ commit: 'b'.repeat(64), lines: '40' })).toEqual({ commit: 'b'.repeat(64), lines: '40', symbol: undefined });
    expect(codeSearch({ commit: 'abc1234', lines: '0', symbol: '-1' })).toEqual({});
    expect(codeSearch({ commit: 'g'.repeat(40), lines: '40-', symbol: 'x' })).toEqual({});
    expect(codeSearch({ lines: '7-7' })).toEqual({ lines: '7' });
  });

  it('parses single lines and ranges', () => {
    expect(parseLines('40')).toEqual({ start: 40, end: 40 });
    expect(parseLines('40-58')).toEqual({ start: 40, end: 58 });
    expect(parseLines('L40')).toBeUndefined();
    expect(parseLines(undefined)).toBeUndefined();
  });

  it('marks only the lines inside the evidence and definition ranges, not the gap between them', () => {
    const lines = layeredLines({ evidence: { start: 24, end: 24 }, definition: { start: 89, end: 93 } }, 100);
    expect(lines.map((item) => item.line)).toEqual([24, 89, 90, 91, 92, 93]);
    expect(lines[0]).toEqual({ line: 24, evidence: true, definition: false });
    expect(layeredLines({ evidence: { start: 3, end: 4 }, definition: { start: 2, end: 9 } }, 5)).toEqual([
      { line: 2, evidence: false, definition: true },
      { line: 3, evidence: true, definition: true },
      { line: 4, evidence: true, definition: true },
      { line: 5, evidence: false, definition: true },
    ]);
  });

  it('selects a line on click and extends from the selection on Shift-click in either direction', () => {
    expect(extendLines({ start: 40, end: 44 }, 12, false)).toEqual({ start: 12, end: 12 });
    expect(extendLines(undefined, 12, true)).toEqual({ start: 12, end: 12 });
    expect(extendLines({ start: 40, end: 40 }, 58, true)).toEqual({ start: 40, end: 58 });
    expect(extendLines({ start: 40, end: 44 }, 30, true)).toEqual({ start: 30, end: 44 });
  });
});

describe('repository paths', () => {
  it('lists ancestors and parents from the root', () => {
    expect(ancestorsOf('src/indexer/claims.rs')).toEqual(['src', 'src/indexer']);
    expect(ancestorsOf('README.md')).toEqual([]);
    expect(parentOf('src/indexer/claims.rs')).toBe('src/indexer');
    expect(parentOf('README.md')).toBe('');
  });
});

describe('forge file URLs', () => {
  const patterns = {
    file: 'https://github.com/o/r/blob/{commit}/{path}',
    lines: 'https://github.com/o/r/blob/{commit}/{path}#L{start}-L{end}',
  };

  it('fills the commit, the escaped path and the line range', () => {
    expect(forgeFileUrl(patterns, sha, 'docs/a b/c#d?.md')).toBe(`https://github.com/o/r/blob/${sha}/docs/a%20b/c%23d%3F.md`);
    expect(forgeFileUrl(patterns, sha, 'src/main.rs', { start: 40, end: 58 })).toBe(
      `https://github.com/o/r/blob/${sha}/src/main.rs#L40-L58`,
    );
  });

  it('refuses abbreviated commits and empty or dot segments', () => {
    expect(forgeFileUrl(patterns, 'abc1234', 'a.md')).toBeUndefined();
    expect(forgeFileUrl(patterns, sha, '../a.md')).toBeUndefined();
    expect(forgeFileUrl(patterns, sha, 'docs//a.md')).toBeUndefined();
  });
});

describe('file tokens', () => {
  it('reads colored tokens per line across chunks and skips plain text and pending chunks', () => {
    const tokens = new FileTokens();
    // Line 0: plain (role 0) then keyword (role 2) at column 4; line 1: no tokens.
    tokens.add({ from: 0, index: Uint32Array.from([0, 6, 6]), flat: Uint32Array.from([0, 4, 0, 4, 2, 2]) });
    const seen: unknown[] = [];
    tokens.forEachToken(0, (column, length, role) => seen.push([column, length, role]));
    tokens.forEachToken(1, () => seen.push('line 1'));
    tokens.forEachToken(2_000, () => seen.push('pending chunk'));
    expect(seen).toEqual([[4, 2, 'keyword']]);
  });
});

describe('syntax marks', () => {
  it('adds the tokens of a line split into several visible ranges once, in order', () => {
    const doc = Text.of(['let a', 'x'.repeat(20), 'b']);
    const tokens = new FileTokens();
    // Line 0: keyword at 0; line 1: string at 2 and at 15; line 2: constant at 0.
    tokens.add({ from: 0, index: Uint32Array.from([0, 3, 9, 12]), flat: Uint32Array.from([0, 3, 2, 2, 3, 3, 15, 3, 3, 0, 1, 4]) });
    const line1 = doc.line(2).from;
    // The second line's middle is hidden (a replaced part or a horizontal gap), so two ranges fall on it.
    const marks = syntaxMarks(
      doc,
      [
        { from: 0, to: line1 + 8 },
        { from: line1 + 14, to: doc.length },
      ],
      tokens,
    );
    const seen: [number, number, string][] = [];
    marks.between(0, doc.length, (from, to, mark) => {
      seen.push([from, to, mark.spec.class]);
    });
    expect(seen).toEqual([
      [0, 3, 'syn-keyword'],
      [line1 + 2, line1 + 5, 'syn-string'],
      [line1 + 15, line1 + 18, 'syn-string'],
      [doc.line(3).from, doc.line(3).from + 1, 'syn-constant'],
    ]);
  });
});
