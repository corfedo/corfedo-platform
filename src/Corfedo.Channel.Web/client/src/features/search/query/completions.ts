import { languageName, languagesMatching } from '@/lib/languages';
import { symbolKinds, type Completion } from '../model';
import { repositoryValue } from './edit';
import { writeValue } from './lexer';
import { canonicalField, readQuery } from './syntax';

/** Field and qualifier names with what they filter, in the order the syntax tips and the query menu list them. */
export const queryFields = [
  { name: 'repo:', detail: 'Repository', scope: true },
  { name: '-repo:', detail: 'Exclude repository', scope: true },
  { name: 'org:', detail: 'Owner', scope: true },
  { name: 'context:', detail: 'Saved context', scope: true },
  { name: 'depends_on:', detail: 'Package dependency', scope: true },
  { name: 'affected_by:', detail: 'Security advisory', scope: true },
  { name: 'file:', detail: 'File path or directory' },
  { name: 'lang:', detail: 'Language' },
  { name: 'sym:', detail: 'Symbol name' },
  { name: 'kind:', detail: 'Symbol kind' },
  { name: 'content:', detail: 'File content' },
  { name: 'type:', detail: 'Result type' },
  { name: 'case:', detail: 'Case sensitivity' },
  { name: 'patterntype:', detail: 'Pattern type' },
  { name: 'archived:', detail: 'Archived repositories', scope: true },
  { name: 'fork:', detail: 'Forked repositories', scope: true },
  { name: 'visibility:', detail: 'Repository visibility', scope: true },
];

const fixedValues: Record<string, { label: string; detail?: string }[]> = {
  kind: symbolKinds.map((label) => ({ label })),
  type: [
    { label: 'file', detail: 'Files with matches' },
    { label: 'path', detail: 'Matching paths' },
    { label: 'symbol', detail: 'Symbol declarations' },
    { label: 'repo', detail: 'Repositories' },
  ],
  case: [{ label: 'yes' }, { label: 'no' }],
  patterntype: [{ label: 'keyword' }, { label: 'literal' }, { label: 'regexp' }],
  select: [{ label: 'repo' }],
  archived: [
    { label: 'yes', detail: 'Include (default)' },
    { label: 'no', detail: 'Exclude' },
    { label: 'only', detail: 'Only archived' },
  ],
  fork: [
    { label: 'yes', detail: 'Include (default)' },
    { label: 'no', detail: 'Exclude' },
    { label: 'only', detail: 'Only forks' },
  ],
  visibility: [{ label: 'any' }, { label: 'public' }, { label: 'private' }],
};

/** Field names offered while typing: a negated form for every field except the options. */
const completableFields = queryFields.filter((field) => !field.name.startsWith('-'));
const options = new Set(['type:', 'case:', 'patterntype:']);

/**
 * A completion in the query menu: accepting it replaces `from`–`to` with `insert`. A field name or a partial value (an
 * ecosystem prefix) keeps completing after it is accepted.
 */
export type QueryCompletion = {
  label: string;
  detail?: string;
  from: number;
  to: number;
  insert: string;
  continues: boolean;
  field: boolean;
  /** The language label of a `lang:` value, shown with its icon. */
  language?: string;
};
/** A group of completions under a heading; `empty` says why a field with value completion has none. */
export type CompletionGroup = { title: string; items: QueryCompletion[]; empty?: string };

/** What the menu says when a field with workspace value completion has no value matching the typed text. */
const noMatches: Record<string, string> = {
  repo: 'No matching repositories',
  org: 'No matching owners',
  context: 'No matching contexts',
  file: 'No matching paths',
  sym: 'No matching symbols',
  depends_on: 'No matching packages',
  affected_by: 'No matching advisories',
};

/**
 * The word at the cursor: the token the lexer reads there, or an empty word in whitespace and after a group's parenthesis. An
 * unterminated quoted value runs to the end of the text, so its word ends at the cursor.
 */
export function wordAt(text: string, cursor: number) {
  const token = readQuery(text).find(
    (token) => token.kind !== 'left' && token.kind !== 'right' && token.from < cursor && cursor <= token.to,
  );
  if (!token) return { from: cursor, to: cursor, before: '' };
  return { from: token.from, to: token.unterminated ? cursor : token.to, before: text.slice(token.from, cursor) };
}

/**
 * Completions for the word at the cursor: values after a known `field:` (fixed lists, or the workspace through `values`), and
 * field names whose start matches the typed word, from two letters so single letters of prose are not interrupted, or for any
 * word on request (`explicit`). Accepting one replaces only that word. A field with value completion and no matching value
 * keeps its group with an `empty` message.
 */
export async function completionsAt(
  text: string,
  cursor: number,
  explicit: boolean,
  values: (field: string, prefix: string, signal: AbortSignal) => Promise<Completion[]>,
  signal: AbortSignal,
): Promise<CompletionGroup | undefined> {
  const word = wordAt(text, cursor);
  const colon = word.before.indexOf(':');
  if (colon >= 0) {
    const typed = word.before.slice(word.before.startsWith('-') ? 1 : 0, colon);
    const field = canonicalField(typed);
    if (!field) return undefined;
    const from = word.from + colon + 1;
    const prefix = word.before.slice(colon + 1).replace(/^"/, '');
    // Languages match by label, display name or alias, and a value completes to its label.
    const fixed =
      field === 'language'
        ? languagesMatching(prefix).map((label) => ({ label, detail: languageName(label) }))
        : fixedValues[field]?.filter((option) => option.label.startsWith(prefix.toLowerCase()));
    const found = fixed ?? (await values(field, prefix, signal));
    const empty = fixed ? 'No matching values' : noMatches[field];
    if (!found.length && !empty) return undefined;
    const title = queryFields.find((entry) => canonicalField(entry.name.replace(/^-|:$/g, '')) === field)?.detail ?? `${typed}:`;
    if (!found.length) return { title, items: [], empty };
    return {
      title,
      items: found.map((option) => {
        const partial = 'partial' in option && !!option.partial;
        // A repository is selected exactly and a context name with spaces is quoted; a partial value continues completing.
        const insert = partial
          ? option.label
          : field === 'repo'
            ? `${repositoryValue(option.label)} `
            : `${writeValue(field, option.label)} `;
        const marker = 'marker' in option ? option.marker : undefined;
        return {
          label: option.label,
          detail: [option.detail, marker].filter(Boolean).join(' · ') || undefined,
          from,
          to: word.to,
          insert,
          continues: partial,
          field: false,
          language: field === 'language' ? option.label : undefined,
        };
      }),
    };
  }
  const negated = word.before.startsWith('-');
  const name = word.before.slice(negated ? 1 : 0).toLowerCase();
  if (!/^[a-z_]*$/.test(name) || (!explicit && name.length < 2)) return undefined;
  const matching = completableFields.filter((field) => field.name.startsWith(name) && !(negated && options.has(field.name)));
  if (!matching.length) return undefined;
  return {
    title: `Filters matching “${word.before}”`,
    items: matching.map((field) => {
      const label = `${negated ? '-' : ''}${field.name}`;
      return {
        label,
        detail: negated ? `Exclude: ${field.detail.toLowerCase()}` : field.detail,
        from: word.from,
        to: word.to,
        insert: label,
        continues: true,
        field: true,
      };
    }),
  };
}
