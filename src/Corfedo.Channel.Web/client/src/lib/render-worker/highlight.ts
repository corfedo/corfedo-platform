import type { GrammarState, HighlighterCore, ThemedToken } from 'shiki/core';
import { createSyntaxHighlighter, loadGrammar } from '@/lib/syntax/grammars';
import { hasGrammar } from '@/lib/syntax/languages';
import { syntaxRoles, syntaxTheme, type SyntaxRole } from '@/lib/syntax/palette';
import { chunkLines, type RoleTokens, type TokenChunk } from '@/lib/syntax/roleTokens';

/* Shiki loads with the first highlighting job of a worker. */
let highlighter: Promise<HighlighterCore> | undefined;
const getHighlighter = () => (highlighter ??= createSyntaxHighlighter());

const roleOf = (color: string | undefined) => {
  const role = color?.match(/--syntax-(\w+)/)?.[1] as SyntaxRole | undefined;
  return role ? Math.max(0, syntaxRoles.indexOf(role)) : 0;
};

/** The role tokens of `lines` from Shiki's themed tokens of the same lines. */
function roleTokens(lines: string[], tokens: ThemedToken[][]): RoleTokens {
  const index = new Uint32Array(lines.length + 1);
  let count = 0;
  lines.forEach((_, line) => {
    index[line] = count;
    count += (tokens[line]?.length ?? 0) * 3;
  });
  index[lines.length] = count;
  const flat = new Uint32Array(count);
  let offset = 0,
    lineStart = 0;
  lines.forEach((text, line) => {
    for (const token of tokens[line] ?? []) {
      flat[offset++] = token.offset - lineStart;
      flat[offset++] = token.content.length;
      flat[offset++] = roleOf(token.color);
    }
    lineStart += text.length + 1;
  });
  return { index, flat };
}

async function grammar(language: string) {
  if (!hasGrammar(language)) throw new Error(`No grammar for ${language}`);
  const core = await getHighlighter();
  return { core, lang: await loadGrammar(core, language) };
}

/** Role tokens of `code` in an engine language label that has a grammar. */
export async function highlightTokens(code: string, language: string): Promise<RoleTokens> {
  const { core, lang } = await grammar(language);
  return roleTokens(code.split('\n'), core.codeToTokensBase(code, { lang, theme: syntaxTheme.name }));
}

/**
 * Role tokens of a whole file in chunks of `chunkLines` lines, from the start of the file; the grammar state carries across chunks, so a
 * comment or string continues into the next chunk.
 */
export async function* fileTokenChunks(code: string, language: string): AsyncGenerator<TokenChunk> {
  const { core, lang } = await grammar(language);
  const lines = code.split('\n');
  let state: GrammarState | undefined;
  for (let from = 0; from < lines.length; from += chunkLines) {
    const part = lines.slice(from, from + chunkLines);
    const tokens = core.codeToTokensBase(part.join('\n'), { lang, theme: syntaxTheme.name, grammarState: state });
    state = core.getLastGrammarState(tokens);
    yield { from, ...roleTokens(part, tokens) };
  }
}
