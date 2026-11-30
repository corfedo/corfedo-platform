import type { Root } from 'hast';
import rehypeRaw from 'rehype-raw';
import rehypeSanitize from 'rehype-sanitize';
import remarkParse from 'remark-parse';
import remarkRehype from 'remark-rehype';
import { unified } from 'unified';
import { documentSchema, markdownPlugins } from '@/lib/markdown/plugins';

/*
 * Stored documents (README, repository Markdown files): GitHub-flavored Markdown with alerts, raw HTML parsed and sanitized by
 * `documentSchema`. remark-rehype's footnote prefix is left to the sanitizer, which prefixes every `id` and `name` once.
 */
const processor = unified()
  .use(remarkParse)
  .use(markdownPlugins)
  .use(remarkRehype, { allowDangerousHtml: true, clobberPrefix: '' })
  .use(rehypeRaw)
  .use(rehypeSanitize, documentSchema)
  .freeze();

/** The sanitized HTML tree of a stored document, with source positions. */
export function documentTree(text: string): Root {
  return processor.runSync(processor.parse(text), text);
}
