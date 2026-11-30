import { describe, expect, it } from 'vitest';
import { exceedsHighlightLimits, hasGrammar } from '@/lib/syntax/languages';
import { chunkLines, forEachToken, type RoleTokens } from '@/lib/syntax/roleTokens';
import { fileTokenChunks, highlightTokens } from './highlight';

/** Each line's non-blank tokens as [text, role]. */
const roles = (code: string, tokens: RoleTokens, from = 0) =>
  code
    .split('\n')
    .slice(from)
    .map((text, line) => {
      const seen: [string, string][] = [];
      forEachToken(tokens, line, (column, length, role) => {
        const part = text.slice(column, column + length).trim();
        if (part) seen.push([part, role]);
      });
      return seen;
    });

describe('syntax highlighting', () => {
  it('colors engine languages with the Corfedo palette roles', async () => {
    const code = '// Tier cap.\npublic Money Evaluate(Cart cart)\n{\n    if (cart.Total < 10) return Money.Zero;\n}';
    expect(roles(code, await highlightTokens(code, 'csharp'))).toEqual([
      [['// Tier cap.', 'comment']],
      [
        ['public', 'keyword'],
        ['Money', 'type'],
        ['Evaluate', 'function'],
        ['(', 'text'],
        ['Cart', 'type'],
        ['cart)', 'text'],
      ],
      [['{', 'text']],
      [
        ['if', 'keyword'],
        ['(cart.', 'text'],
        ['Total', 'constant'],
        ['<', 'text'],
        ['10', 'constant'],
        [')', 'text'],
        ['return', 'keyword'],
        ['Money.', 'text'],
        ['Zero', 'constant'],
        [';', 'text'],
      ],
      [['}', 'text']],
    ]);
  });

  it('resolves engine labels whose grammar has another name', async () => {
    const code = 'claude mcp add --transport http';
    expect(roles(code, await highlightTokens(code, 'shell'))[0]).toEqual([
      ['claude', 'function'],
      ['mcp', 'text'],
      ['add', 'text'],
      ['--transport', 'constant'],
      ['http', 'text'],
    ]);
  });

  it('carries the grammar state from one file chunk into the next', async () => {
    const code = [...Array(chunkLines - 1).fill('x = 1;'), '/* starts', 'ends */ y = 2;'].join('\n');
    const chunks = [];
    for await (const chunk of fileTokenChunks(code, 'javascript')) chunks.push(chunk);
    expect(chunks.map((chunk) => chunk.from)).toEqual([0, chunkLines]);
    expect(roles(code, chunks[1], chunkLines)[0]).toEqual([
      ['ends */', 'comment'],
      ['y =', 'text'],
      ['2', 'constant'],
      [';', 'text'],
    ]);
  });

  it('fails for languages without a grammar', async () => {
    await expect(highlightTokens('x', 'toString')).rejects.toThrow('No grammar for toString');
  });

  it('leaves languages without a grammar and oversized content to plain text', () => {
    expect(hasGrammar('csharp')).toBe(true);
    expect(hasGrammar('text')).toBe(false);
    expect(hasGrammar('toString')).toBe(false);
    expect(exceedsHighlightLimits(Array(2_001).fill('x').join('\n'))).toBe(true);
    expect(exceedsHighlightLimits(Array(2_000).fill('x').join('\n'))).toBe(false);
    expect(exceedsHighlightLimits('x'.repeat(200_001))).toBe(true);
  });
});
