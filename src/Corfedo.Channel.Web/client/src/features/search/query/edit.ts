import { languageLabel } from '@/lib/languages';
import { writeValue } from './lexer';
import { hoist, readQuery, scopeUnions, topFilters, topLevel, topLevelOr, wholeUnion, type QueryToken } from './syntax';

/*
 * Query text edits for the page's scope actions: facets, result menus and
 * Search within narrow the search by changing the filters in the text, which is the only place scope lives.
 * Repositories and directories are written as anchored regular expressions so they select exactly one name or prefix. Filters apply to the
 * whole query where the Gateway reads them so: outside parentheses, and in text whose top level is an `or`, in a run of filters at its
 * start or end.
 */

/** A page action that narrows the search to, or away from, a repository or one of its directories. */
export type Narrowing =
  | { kind: 'repository'; repository: string }
  | { kind: 'exclude'; repository: string }
  | { kind: 'directory'; repository: string; path: string };

const escapeRegex = (value: string) => value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
const unescapeRegex = (value: string) => value.replace(/\\(.)/g, '$1');
/** The literal a regular expression matches, when it is only escaped literal characters. */
const literalOf = (pattern: string) => {
  const literal = unescapeRegex(pattern);
  return escapeRegex(literal) === pattern ? literal : undefined;
};

/** The repository names a `repo:` value selects exactly (`^acme/a$|^acme/b$`), or undefined for any other pattern. */
export function exactRepositories(value: string): string[] | undefined {
  const names = value.split('|').map((part) => {
    const inner = /^\^(.+)\$$/.exec(part)?.[1];
    return inner && literalOf(inner);
  });
  return names.every((name) => name) ? (names as string[]) : undefined;
}
/** The `repo:` value that selects exactly the named repositories. */
export const repositoryValue = (...names: string[]) => writeValue('repo', names.map((name) => `^${escapeRegex(name)}$`).join('|'));
const repositoryFilter = (names: string[], exclude = false) => `${exclude ? '-' : ''}repo:${repositoryValue(...names)}`;

/** The directory a `file:` value restricts to (`^src/Pricing/`), or undefined for any other pattern. */
export function directoryOf(value: string) {
  const inner = /^\^(.+)\/$/.exec(value)?.[1];
  return inner && literalOf(inner);
}
const directoryFilter = (path: string) => `file:${writeValue('file', `^${escapeRegex(path)}/`)}`;

/** The filters of a field outside parentheses, negated with `-` or `not` or not. */
const fields = (tokens: QueryToken[], field: string, negated = false) =>
  topFilters(tokens).filter((filter) => filter.name === field && filter.negated === negated);

/** Positive `repo:` filters and unions of them that select exact names, with those names. */
function repositorySelections(tokens: QueryToken[]): { filter: Span; names: string[] }[] {
  const unions = scopeUnions(tokens).flatMap((union) => {
    const names = union.filters.map((token) => (token.filter!.name === 'repo' ? exactRepositories(token.text) : undefined));
    return names.every(Boolean) ? [{ filter: union, names: names.flatMap((name) => name!) }] : [];
  });
  return [
    ...fields(tokens, 'repo').flatMap((filter) => {
      const names = exactRepositories(filter.value);
      return names ? [{ filter, names }] : [];
    }),
    ...unions,
  ];
}
export const selectedRepositories = (tokens: QueryToken[]) => new Set(repositorySelections(tokens).flatMap((selection) => selection.names));
export const selectedValues = (tokens: QueryToken[], field: 'org') =>
  new Set(owners(tokens, field).values.map((value) => value.toLowerCase()));
/** The `org:` filters outside parentheses and the unions made only of them, with their values. */
function owners(tokens: QueryToken[], field: 'org') {
  const unions = scopeUnions(tokens).filter((union) => union.filters.every((token) => token.filter!.name === field));
  const single = fields(tokens, field);
  return {
    removed: [...single, ...unions] as Span[],
    values: [...single.map((filter) => filter.value), ...unions.flatMap((union) => union.filters.map((token) => token.text))],
  };
}

type Span = { from: number; to: number };
/**
 * The text with `remove` deleted and `add` written where the first removed span was, or at the end. When the Gateway would not apply the
 * added filter to the whole query, as beside a top-level `or` outside the runs of filters around it, the rest of the text is written in
 * parentheses before it instead, with its scope filters and options outside, where they must stay: `foo OR lang:rust` with `lang:go` is
 * `(foo OR lang:rust) lang:go`.
 */
function replace(text: string, remove: Span[], add?: string) {
  const { text: written, at } = splice(text, remove, add);
  if (!add || at === undefined) return written;
  const tokens = readQuery(written);
  if (!topLevelOr(tokens)) return written;
  const runs = hoist(tokens);
  const first = tokens.findIndex((token) => token.from >= at);
  const applies = runs && (first + readQuery(add).length <= runs.lead || first >= runs.trail);
  return applies ? written : `${grouped(splice(text, remove).text)} ${add}`.trim();
}

/** The text in parentheses, except its scope filters and unions and its options, which follow it; a whole-text union is one group. */
function grouped(text: string) {
  const tokens = readQuery(text);
  if (wholeUnion(tokens)) return `(${text})`;
  const outside: Span[] = [
    ...scopeUnions(tokens),
    ...tokens.flatMap((token, index) => {
      if (token.kind !== 'filter' || token.depth !== 0 || !['scope', 'modifier', 'option'].includes(token.filter!.role)) return [];
      const before = tokens[index - 1];
      return [{ from: !token.negated && before?.kind === 'not' && before.depth === 0 ? before.from : token.from, to: token.to }];
    }),
  ].sort((left, right) => left.from - right.from);
  const rest = splice(text, outside).text;
  return [rest && `(${rest})`, ...outside.map((span) => text.slice(span.from, span.to))].filter(Boolean).join(' ');
}

/** The text with the spans deleted and `add` written where the first of them was, or at the end; `at` is where `add` starts. */
function splice(text: string, remove: Span[], add?: string): { text: string; at?: number } {
  const ordered = [...remove].sort((left, right) => right.from - left.from);
  let result = text;
  let at: number | undefined;
  for (const [index, token] of ordered.entries()) {
    const insert = index === ordered.length - 1 && add ? ` ${add}` : '';
    const head = result.slice(0, token.from).trimEnd();
    if (insert) at = head.length + 1;
    result = `${head}${insert} ${result.slice(token.to).trimStart()}`;
  }
  if (!ordered.length && add) {
    result = `${text} ${add}`;
    at = text.length + 1;
  }
  const leading = result.length - result.trimStart().length;
  return { text: result.trim(), at: at === undefined ? undefined : at - leading };
}

/** Selects or deselects a repository; several selected repositories are one `repo:` alternation, because each filter narrows. */
export function toggleRepository(text: string, name: string) {
  const tokens = readQuery(text);
  const selections = repositorySelections(tokens);
  const names = new Set(selections.flatMap((selection) => selection.names));
  if (names.has(name)) names.delete(name);
  else names.add(name);
  const excluded = fields(tokens, 'repo', true).filter((filter) => exactRepositories(filter.value)?.includes(name));
  return replace(
    text,
    [...selections.map((selection) => selection.filter), ...excluded],
    names.size ? repositoryFilter([...names]) : undefined,
  );
}

/** Excludes a repository, or removes its exclusion. */
export function toggleExcludedRepository(text: string, name: string) {
  const tokens = readQuery(text);
  const excluded = fields(tokens, 'repo', true).filter(
    (filter) => exactRepositories(filter.value)?.length === 1 && exactRepositories(filter.value)![0] === name,
  );
  if (excluded.length) return replace(text, excluded);
  const selections = repositorySelections(tokens).filter((selection) => selection.names.includes(name));
  const remaining = [...new Set(selections.flatMap((selection) => selection.names))].filter((item) => item !== name);
  const narrowed = replace(
    text,
    selections.map((selection) => selection.filter),
    remaining.length ? repositoryFilter(remaining) : undefined,
  );
  return replace(narrowed, [], repositoryFilter([name], true));
}

/** Narrows to a repository or one of its directories, replacing the repositories and directories selected before. */
export function narrow(text: string, narrowing: Narrowing) {
  const tokens = readQuery(text);
  if (narrowing.kind === 'exclude')
    return fields(tokens, 'repo', true).some((filter) => exactRepositories(filter.value)?.includes(narrowing.repository))
      ? text
      : toggleExcludedRepository(text, narrowing.repository);
  const previous = [
    ...repositorySelections(tokens).map((selection) => selection.filter),
    ...fields(tokens, 'file').filter((filter) => directoryOf(filter.value)),
  ];
  // The repository root (`.`) is the whole repository.
  const directory = narrowing.kind === 'directory' && narrowing.path !== '.' && narrowing.path;
  const filters = [repositoryFilter([narrowing.repository]), directory && directoryFilter(directory)].filter(Boolean).join(' ');
  return replace(text, previous, filters);
}

/**
 * Adds an owner, or removes it when selected, comparing names case-insensitively as the facets do; several owners are one union
 * `(org:a or org:b)`, since a repository has one owner.
 */
export function toggleOwner(text: string, owner: string) {
  const { removed, values } = owners(readQuery(text), 'org');
  const same = (value: string) => value.toLowerCase() === owner.toLowerCase();
  const selected = [...new Set(values)];
  const next = selected.some(same) ? selected.filter((value) => !same(value)) : [...selected, owner];
  // A union's filters are written inside its parentheses.
  const filters = next.map((value) => `org:${writeValue('org', value, next.length > 1 ? 1 : 0)}`);
  return replace(text, removed, filters.length > 1 ? `(${filters.join(' or ')})` : filters[0]);
}

export const removeTokens = (text: string, spans: Span[]) => replace(text, spans);

/** The language label a `lang:` value names, an alias resolved; any other value lowercase. */
const languageOf = (value: string) => languageLabel(value) ?? value.toLowerCase();

/** The language the text selects; it is one filter, since several would each narrow. */
export const selectedLanguage = (tokens: QueryToken[]) => {
  const value = fields(tokens, 'language').at(0)?.value;
  return value === undefined ? undefined : languageOf(value);
};

/** Selects a language, replacing any other, or removes it when it is the one selected. */
export function toggleLanguage(text: string, language: string) {
  const existing = fields(readQuery(text), 'language');
  return replace(
    text,
    existing,
    existing.some((filter) => languageOf(filter.value) === language) ? undefined : `lang:${writeValue('lang', language)}`,
  );
}

/** Whether the text asks for files, file names or repositories with matching files, which the tally counts; not for symbols or repository names. */
export const countsFiles = (tokens: QueryToken[]) =>
  !topFilters(tokens).some(
    (filter) =>
      (filter.name === 'type' && ['symbol', 'repo'].includes(filter.value.toLowerCase())) ||
      (filter.name === 'select' && filter.value.toLowerCase().startsWith('symbol')),
  );

/** Whether the text asks for symbol results (`type:symbol`). */
export const showsSymbols = (tokens: QueryToken[]) => fields(tokens, 'type').some((filter) => filter.value.toLowerCase() === 'symbol');

/** The text asking for symbol results, or for code results without `type:symbol`. */
export function withSymbols(text: string, symbols: boolean) {
  const existing = fields(readQuery(text), 'type').filter((filter) => filter.value.toLowerCase() === 'symbol');
  return symbols ? (existing.length ? text : replace(text, [], 'type:symbol')) : replace(text, existing);
}

/** An option the query field's toggles write: matching case, and reading bare words as regular expressions. */
export type ToggleOption = { name: 'case'; value: 'yes' } | { name: 'patterntype'; value: 'regexp' };

/** Whether the text sets the option for the whole query. */
export const hasOption = (tokens: QueryToken[], option: ToggleOption) =>
  fields(tokens, option.name).some((filter) => filter.value.toLowerCase() === option.value);

/** The text with the option set, in place of another value of it, or without it. */
export function withOption(text: string, option: ToggleOption, on: boolean) {
  const existing = fields(readQuery(text), option.name);
  return on
    ? replace(text, existing, `${option.name}:${option.value}`)
    : replace(
        text,
        existing.filter((filter) => filter.value.toLowerCase() === option.value),
      );
}

/** The repositories exact negated `repo:` selectors exclude. */
export const excludedRepositories = (tokens: QueryToken[]) =>
  new Set(fields(tokens, 'repo', true).flatMap((filter) => exactRepositories(filter.value) ?? []));

/** The words a Symbols query looks up: its unquoted words and the words of its phrases. */
export const lookupWords = (tokens: QueryToken[]) =>
  words(tokens).flatMap((token) => (token.quoted ? token.text.split(/\s+/).filter(Boolean) : [token.text]));

/** The text with its words and phrases replaced by one word, keeping every filter. */
export function withOneWord(text: string, word: string) {
  return replace(text, words(readQuery(text)), word);
}

/** The words and phrases outside parentheses. */
const words = (tokens: QueryToken[]) =>
  topLevel(tokens).filter((token) => token.kind === 'term' && !token.regex && !token.unterminated && !token.negated && !token.filter);
