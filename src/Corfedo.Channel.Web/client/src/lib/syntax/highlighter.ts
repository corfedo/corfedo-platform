import { useRenderJob } from '@/lib/render-worker/useRenderJob';
import { exceedsHighlightLimits, hasGrammar } from './languages';
import type { RoleTokens } from './roleTokens';

/**
 * Role tokens for `code` in an engine language label, highlighted in the render worker. Returns undefined while it runs, when it fails or
 * runs out of time, and for languages without a grammar or content above the highlight limits; callers render plain text in that case.
 */
export function useSyntaxTokens(code: string, language: string | undefined): RoleTokens | undefined {
  const highlightable = !!language && hasGrammar(language) && !exceedsHighlightLimits(code);
  const job = highlightable ? { kind: 'tokens' as const, code, language } : undefined;
  return useRenderJob(job)?.result;
}
