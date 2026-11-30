import { RangeSetBuilder, type Text } from '@codemirror/state';
import { Decoration, type DecorationSet } from '@codemirror/view';
import { syntaxRoles } from '@/lib/syntax/palette';
import type { FileTokens } from '@/lib/syntax/roleTokens';

const roleMarks = syntaxRoles.map((role) => Decoration.mark({ class: `syn-${role}` }));

/**
 * Syntax color marks of the lines that `ranges` touch, from the file's role tokens. `ranges` are sorted and disjoint, like
 * `EditorView.visibleRanges`. A long line can fall into several of them, split by its replaced end or by a horizontal gap; its tokens
 * are added once, for the whole line.
 */
export function syntaxMarks(doc: Text, ranges: readonly { from: number; to: number }[], tokens: FileTokens): DecorationSet {
  const builder = new RangeSetBuilder<Decoration>();
  let next = 1;
  for (const { from, to } of ranges) {
    const last = doc.lineAt(to).number;
    for (let number = Math.max(next, doc.lineAt(from).number); number <= last; number++) {
      const line = doc.line(number);
      tokens.forEachToken(number - 1, (column, length, role) => {
        const start = Math.min(line.to, line.from + column),
          end = Math.min(line.to, start + length);
        if (end > start) builder.add(start, end, roleMarks[syntaxRoles.indexOf(role)]);
      });
    }
    next = last + 1;
  }
  return builder.finish();
}
