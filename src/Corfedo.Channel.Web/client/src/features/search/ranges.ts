/*
 * Match ranges arrive as half-open UTF-8 byte offsets into the text they belong to;
 * JavaScript strings index UTF-16 code units. Lines split on LF; a CR before LF counts toward offsets and is not displayed.
 */

export type ByteRange = { start: number; end: number };

const utf8Width = (code: number) => (code < 0x80 ? 1 : code < 0x800 ? 2 : code < 0x10000 ? 3 : 4);

/**
 * The UTF-16 ranges of byte ranges over `text`. A start inside a character moves to the character's start and an end inside one to
 * its end; offsets past the text end at its length. Lone surrogates count as the three bytes of their replacement character.
 */
export function utf16Ranges(text: string, ranges: readonly ByteRange[]): [number, number][] {
  if (!ranges.length) return [];
  const points = [...new Set(ranges.flatMap((range) => [range.start, range.end]))].sort((left, right) => left - right);
  const floor = new Map<number, number>();
  const ceiling = new Map<number, number>();
  let next = 0;
  let byte = 0;
  for (let index = 0; index < text.length && next < points.length;) {
    const code = text.codePointAt(index)!;
    const width = utf8Width(code);
    const units = code > 0xffff ? 2 : 1;
    while (next < points.length && points[next] < byte + width) {
      const point = points[next++];
      floor.set(point, index);
      ceiling.set(point, point === byte ? index : index + units);
    }
    byte += width;
    index += units;
  }
  for (; next < points.length; next++) {
    floor.set(points[next], text.length);
    ceiling.set(points[next], text.length);
  }
  return ranges.map((range) => [floor.get(range.start)!, Math.max(floor.get(range.start)!, ceiling.get(range.end)!)]);
}

/**
 * The displayed lines of `text` (without a final empty line after a trailing LF, and without CR before LF) and, by line number, the
 * non-empty parts of UTF-16 `ranges` on each line. Ranges may overlap, touch or span lines.
 */
export function textLines(text: string, firstLine: number, ranges: readonly [number, number][]) {
  const raw = text.split('\n');
  if (raw.length > 1 && raw.at(-1) === '') raw.pop();
  const lines: string[] = [];
  const matches = new Map<number, [number, number][]>();
  let start = 0;
  raw.forEach((line, index) => {
    const shown = line.endsWith('\r') ? line.slice(0, -1) : line;
    const within = ranges
      .filter(([from, to]) => to > from && from < start + shown.length && to > start)
      .map(([from, to]) => [Math.max(from, start) - start, Math.min(to, start + shown.length) - start] as [number, number]);
    if (within.length) matches.set(firstLine + index, within);
    lines.push(shown);
    start += line.length + 1;
  });
  return { lines, matches };
}
