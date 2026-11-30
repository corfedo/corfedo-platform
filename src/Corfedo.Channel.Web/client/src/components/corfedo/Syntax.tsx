import type { ReactNode } from 'react';
import type { SyntaxRole } from '@/lib/syntax/palette';
import { forEachToken, type RoleTokens } from '@/lib/syntax/roleTokens';
import { cn } from '@/lib/utils';

const match = 'rounded-[2px] bg-match underline decoration-match-underline decoration-2 underline-offset-[3px]';
const roleClass = (role: SyntaxRole | undefined) => (role && role !== 'text' ? `syn-${role}` : undefined);

/** The colored segments of `text`, line `line` of `tokens`; text the tokens do not cover is plain. */
function segments(text: string, tokens: RoleTokens | undefined, line: number) {
  const parts: { text: string; role?: SyntaxRole }[] = [];
  let covered = 0;
  if (tokens)
    forEachToken(tokens, line, (column, length, role) => {
      if (column > covered) parts.push({ text: text.slice(covered, column) });
      const end = Math.min(text.length, column + length);
      if (end > column) parts.push({ text: text.slice(column, end), role });
      covered = Math.max(covered, end);
    });
  if (covered < text.length) parts.push({ text: text.slice(covered) });
  return parts;
}

/**
 * Line `line` of code: syntax-colored when `tokens` (role tokens of the whole block) are available, otherwise plain text. Empty lines keep
 * their height. `matches` are half-open UTF-16 ranges within the line that carry the exact-match layer.
 */
export function SyntaxLine({
  text,
  tokens,
  line,
  matches,
}: {
  text: string;
  tokens: RoleTokens | undefined;
  line: number;
  matches?: [number, number][];
}) {
  if (!text) return ' ';
  const parts = segments(text, tokens, line);
  if (!matches?.length) {
    if (!tokens) return text;
    return parts.map((part, index) => (
      <span key={index} className={roleClass(part.role)}>
        {part.text}
      </span>
    ));
  }
  // Split the colored segments at match boundaries so matched characters keep their syntax color.
  const output: ReactNode[] = [];
  let offset = 0;
  for (const segment of parts) {
    let start = 0;
    while (start < segment.text.length) {
      const position = offset + start;
      const inside = matches.find(([from, to]) => position >= from && position < to);
      const boundary = inside
        ? inside[1]
        : Math.min(...matches.map(([from]) => from).filter((from) => from > position), offset + segment.text.length);
      const end = Math.min(boundary, offset + segment.text.length) - offset;
      const piece = segment.text.slice(start, end);
      output.push(
        inside ? (
          <mark key={output.length} className={cn(match, roleClass(segment.role))}>
            {piece}
          </mark>
        ) : (
          <span key={output.length} className={roleClass(segment.role)}>
            {piece}
          </span>
        ),
      );
      start = end;
    }
    offset += segment.text.length;
  }
  return output;
}

/** The match ranges of each line of `text` (starting at `firstLine`), from ranges over the whole text. */
export function rangesByLine(text: string, firstLine: number, ranges: [number, number][]) {
  const lines = new Map<number, [number, number][]>();
  let start = 0;
  text.split('\n').forEach((line, index) => {
    const end = start + line.length;
    const within = ranges
      .filter(([from, to]) => from < end + 1 && to > start && to > from)
      .map(([from, to]) => [Math.max(from, start) - start, Math.min(to, end) - start] as [number, number])
      .filter(([from, to]) => to > from);
    if (within.length) lines.set(firstLine + index, within);
    start = end + 1;
  });
  return lines;
}
