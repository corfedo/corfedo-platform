import { syntaxRoles, type SyntaxRole } from './palette';

/**
 * Syntax tokens of consecutive lines: line i's (column, length, role index) triples are `flat[index[i]]` to `flat[index[i + 1]]`. Columns
 * and lengths are UTF-16 code units; role indexes point into `syntaxRoles`.
 */
export type RoleTokens = { index: Uint32Array; flat: Uint32Array };

/** Calls `token` for each token on 0-based `line`, plain text included; nothing for a line outside `tokens`. */
export function forEachToken(tokens: RoleTokens, line: number, token: (column: number, length: number, role: SyntaxRole) => void) {
  if (line < 0 || line + 1 >= tokens.index.length) return;
  for (let offset = tokens.index[line]; offset < tokens.index[line + 1]; offset += 3)
    token(tokens.flat[offset], tokens.flat[offset + 1], syntaxRoles[tokens.flat[offset + 2]] ?? 'text');
}

/** Lines per chunk of a file's tokens; the render worker posts each chunk as it completes. */
export const chunkLines = 2_000;

/** Tokens of lines `from`… of a file. */
export type TokenChunk = RoleTokens & { from: number };

/** Syntax tokens of a whole file, filled chunk by chunk from the start of the file. */
export class FileTokens {
  private readonly chunks: TokenChunk[] = [];

  add(chunk: TokenChunk) {
    this.chunks[chunk.from / chunkLines] = chunk;
  }

  /** Calls `token` for each colored token on 0-based `line`; nothing while that line's chunk is pending. */
  forEachToken(line: number, token: (column: number, length: number, role: SyntaxRole) => void) {
    const chunk = this.chunks[Math.floor(line / chunkLines)];
    if (chunk)
      forEachToken(chunk, line - chunk.from, (column, length, role) => {
        if (role !== 'text') token(column, length, role);
      });
  }
}
