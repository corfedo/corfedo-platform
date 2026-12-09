import remarkGfm from 'remark-gfm';
import { defaultSchema, type Options as SanitizeSchema } from 'rehype-sanitize';

/*
 * The Markdown syntax tree plugins of every Markdown surface and the HTML schema of stored documents. They do not depend on React or the
 * DOM, so the render worker parses documents with them.
 */

type MarkdownNode = {
  type: string;
  url?: string;
  value?: string;
  children?: MarkdownNode[];
  data?: { hProperties?: Record<string, unknown> };
};
const citedKey = (node: MarkdownNode | undefined) =>
  node?.type === 'link' ? /^cite:(c[0-9]+)(?::|$)/.exec(node.url ?? '')?.[1] : undefined;
const separator = (node: MarkdownNode | undefined) => node?.type === 'text' && /^[\s,;]*$/.test(node.value ?? '');

/**
 * Merges citations of one file that follow each other, separated by at most spaces, commas or semicolons, into the first one; the
 * merged citations' targets reach the reference renderer as `also`.
 */
function mergeAdjacentCitations() {
  const merge = (node: MarkdownNode) => {
    if (!node.children) return;
    const children: MarkdownNode[] = [];
    for (const child of node.children) {
      merge(child);
      const key = citedKey(child);
      const between = separator(children.at(-1)) ? 1 : 0;
      const previous = children.at(-1 - between);
      if (key && citedKey(previous) === key) {
        children.splice(children.length - between);
        const properties = previous!.data?.hProperties ?? {};
        previous!.data = {
          ...previous!.data,
          hProperties: { ...properties, dataAlso: [properties.dataAlso, child.url].filter(Boolean).join(' ') },
        };
      } else children.push(child);
    }
    node.children = children;
  };
  return (tree: MarkdownNode) => merge(tree);
}

const bareCitation = /\[cite:(c[1-9][0-9]{0,8}(?::[1-9][0-9]{0,8}(?:-[1-9][0-9]{0,8})?)?)\]/g;

/**
 * Turns a citation written without a label, `[cite:c12]`, `[cite:c12:40-58]` or `[cite:c12:40]`, into the `cite:` link a labelled one
 * is; it keeps its text as the label. Code spans and blocks are not text nodes, so citations shown as code stay text.
 */
function bareCitations() {
  const visit = (node: MarkdownNode) => {
    if (!node.children || node.type === 'link') return;
    node.children = node.children.flatMap((child) => {
      if (child.type !== 'text' || !child.value?.includes('[cite:')) {
        visit(child);
        return [child];
      }
      const parts: MarkdownNode[] = [];
      let last = 0;
      for (const match of child.value.matchAll(bareCitation)) {
        if (match.index > last) parts.push({ type: 'text', value: child.value.slice(last, match.index) });
        parts.push({ type: 'link', url: `cite:${match[1]}`, children: [{ type: 'text', value: match[0] }] });
        last = match.index + match[0].length;
      }
      if (last < child.value.length) parts.push({ type: 'text', value: child.value.slice(last) });
      return parts;
    });
  };
  return (tree: MarkdownNode) => visit(tree);
}

/**
 * Removes parentheses that hold only citations, `claim ([a](cite:c1), [b](cite:c2)).`, since citations render as chips: the chips take the
 * parentheses' place. Parentheses with any other text stay.
 */
function unwrapCitations() {
  const visit = (node: MarkdownNode) => {
    if (!node.children) return;
    node.children.forEach(visit);
    const children = node.children;
    for (let open = 0; open < children.length; open++) {
      const before = children[open];
      if (before.type !== 'text' || !/\(\s*$/.test(before.value ?? '')) continue;
      // The citations and the separators between them; the text after the last citation must close the parenthesis.
      let close = open + 1,
        last = -1;
      for (; close < children.length && (citedKey(children[close]) || separator(children[close])); close++)
        if (citedKey(children[close])) last = close;
      close = last + 1;
      const after = children[close];
      if (last < 0 || after?.type !== 'text' || !/^\s*\)/.test(after.value ?? '')) continue;
      before.value = before.value!.replace(/\(\s*$/, '');
      after.value = after.value!.replace(/^\s*\)/, '');
      // The text after the parenthesis can open the next one.
      open = close - 1;
    }
  };
  return (tree: MarkdownNode) => visit(tree);
}

export const alertTypes = ['note', 'tip', 'important', 'warning', 'caution'] as const;
export type AlertType = (typeof alertTypes)[number];
const alertMarker = /^\[!(note|tip|important|warning|caution)\][ \t]*(?:\n|$)/i;

/**
 * GitHub alerts: a top-level blockquote whose first line is only `[!NOTE]`, `[!TIP]`, `[!IMPORTANT]`, `[!WARNING]` or `[!CAUTION]`, in any
 * case. The marker is removed and the blockquote carries the type as `data-alert`. Raw HTML is not Markdown, so a `[!NOTE]` written
 * inside an HTML blockquote stays text, as on GitHub.
 */
function githubAlerts() {
  return (tree: MarkdownNode) => {
    for (const quote of tree.children ?? []) {
      const paragraph = quote.type === 'blockquote' ? quote.children?.[0] : undefined;
      const text = paragraph?.type === 'paragraph' ? paragraph.children?.[0] : undefined;
      const marker = text?.type === 'text' ? alertMarker.exec(text.value ?? '') : null;
      if (!marker) continue;
      text!.value = text!.value!.slice(marker[0].length);
      if (!text!.value) paragraph!.children!.shift();
      if (paragraph!.children![0]?.type === 'break') paragraph!.children!.shift();
      if (!paragraph!.children!.length) quote.children!.shift();
      quote.data = { ...quote.data, hProperties: { ...quote.data?.hProperties, dataAlert: marker[1].toLowerCase() } };
    }
  };
}

export const markdownPlugins = [remarkGfm, githubAlerts, bareCitations, unwrapCitations, mergeAdjacentCitations];

/**
 * The HTML a stored document may contain: GitHub's allowlist from `defaultSchema`, without `source` (no `srcset` reaches the browser; a
 * `picture` shows its fallback `img`), styles (a `style` element is dropped with its content), classes other than the ones GFM output uses,
 * form and keyboard attributes (`accessKey`, `tabIndex`), and URL schemes the link renderer would drop. Every URL attribute it allows
 * (`href`, `src`, `cite`) has its schemes listed, so the schema alone decides which URLs a document keeps. `id` and `name` keep the
 * `user-content-` prefix. Every `input` renders as a disabled checkbox, the only form task lists need.
 */
export const documentSchema: SanitizeSchema = {
  ...defaultSchema,
  tagNames: defaultSchema.tagNames!.filter((name) => name !== 'source'),
  attributes: {
    ...Object.fromEntries(Object.entries(defaultSchema.attributes!).filter(([name]) => name !== 'source' && name !== '*')),
    blockquote: ['cite', ['dataAlert', ...alertTypes]],
    details: ['open'],
    img: ['alt', 'src', 'width', 'height', 'ariaLabel'],
    input: [['disabled', true], ['type', 'checkbox'], 'checked'],
    ol: [...defaultSchema.attributes!.ol!, 'start'],
    td: ['colSpan', 'rowSpan', 'headers', 'vAlign'],
    th: ['colSpan', 'rowSpan', 'headers', 'scope', 'vAlign'],
    '*': ['align', 'dir', 'id', 'lang', 'name', 'title'],
  },
  protocols: { href: ['http', 'https', 'mailto'], src: ['http', 'https'], cite: ['http', 'https'] },
  strip: ['script', 'style'],
};
