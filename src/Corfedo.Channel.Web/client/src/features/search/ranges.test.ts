import { describe, expect, it } from 'vitest';
import { textLines, utf16Ranges } from './ranges';

const bytes = (text: string, from: string) => {
  const index = text.indexOf(from);
  return new TextEncoder().encode(text.slice(0, index)).length;
};
const range = (text: string, from: string) => ({
  start: bytes(text, from),
  end: bytes(text, from) + new TextEncoder().encode(from).length,
});

describe('byte ranges', () => {
  it('converts UTF-8 offsets around non-ASCII text, emoji and surrogate pairs', () => {
    const text = 'zażółć 😀 gęś';
    const [[from, to]] = utf16Ranges(text, [range(text, 'gęś')]);
    expect(text.slice(from, to)).toBe('gęś');
    const [[emojiFrom, emojiTo]] = utf16Ranges(text, [range(text, '😀')]);
    expect([emojiTo - emojiFrom, text.slice(emojiFrom, emojiTo)]).toEqual([2, '😀']);
    // An offset inside a character widens to the whole character.
    expect(utf16Ranges('a😀b', [{ start: 2, end: 3 }])).toEqual([[1, 3]]);
  });
  it('keeps combining characters, tabs and lone surrogates at their encoded width', () => {
    const combining = 'e\u0301x';
    expect(
      utf16Ranges(combining, [
        { start: 3, end: 4 },
        { start: 0, end: 3 },
      ]),
    ).toEqual([
      [2, 3],
      [0, 2],
    ]);
    expect(utf16Ranges('\tvalue', [{ start: 1, end: 6 }])).toEqual([[1, 6]]);
    expect(utf16Ranges('\ud800x', [{ start: 3, end: 4 }])).toEqual([[1, 2]]);
  });
  it('keeps overlapping, adjacent and zero-width ranges and clamps offsets past the end', () => {
    expect(
      utf16Ranges('abcdef', [
        { start: 0, end: 3 },
        { start: 1, end: 2 },
        { start: 3, end: 4 },
        { start: 4, end: 4 },
        { start: 5, end: 99 },
      ]),
    ).toEqual([
      [0, 3],
      [1, 2],
      [3, 4],
      [4, 4],
      [5, 6],
    ]);
    expect(utf16Ranges('abc', [{ start: 10, end: 20 }])).toEqual([[3, 3]]);
    expect(utf16Ranges('abc', [])).toEqual([]);
  });
  it('converts offsets at the end of very long lines', () => {
    const text = `${'x'.repeat(200_000)}é!`;
    expect(utf16Ranges(text, [{ start: 200_002, end: 200_003 }])).toEqual([[200_001, 200_002]]);
  });
});

describe('text lines', () => {
  it('splits CRLF text, hides CR and numbers lines from the chunk start', () => {
    const text = 'ab\r\ncd\r\n';
    const { lines, matches } = textLines(text, 40, utf16Ranges(text, [{ start: 1, end: 3 }, range(text, 'cd')]));
    expect(lines).toEqual(['ab', 'cd']);
    expect([...matches]).toEqual([
      [40, [[1, 2]]],
      [41, [[0, 2]]],
    ]);
  });
  it('splits a range across lines, keeps overlapping and adjacent parts and drops zero-width ones', () => {
    const text = 'first\n\tsecond\nthird';
    const { lines, matches } = textLines(text, 1, [
      [3, 10],
      [8, 9],
      [9, 10],
      [15, 15],
    ]);
    expect(lines).toEqual(['first', '\tsecond', 'third']);
    expect(matches.get(1)).toEqual([[3, 5]]);
    expect(matches.get(2)).toEqual([
      [0, 4],
      [2, 3],
      [3, 4],
    ]);
    expect(matches.has(3)).toBe(false);
  });
});
