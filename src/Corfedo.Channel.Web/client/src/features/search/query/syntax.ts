import { findFilter, readQuery, type QueryToken } from './lexer';

/*
 * The structure of search text the page reads for highlighting and its edits, over the
 * tokens of the lexer port. The Gateway decides how text runs and reports its problems on every page; nothing here predicts either.
 */

export { readQuery, type QueryToken };

/** The canonical name of a filter as typed (`lang` → `language`), or undefined for text that only looks like one. */
export const canonicalField = (name: string) => findFilter(name)?.name;

/** The kinds of highlighted spans: field names, filter values, operators, phrases, patterns, parentheses and unterminated quotes. */
export type HighlightStyle = 'field' | 'value' | 'operator' | 'phrase' | 'regex' | 'paren' | 'invalid';
export type Highlight = { from: number; to: number; style: HighlightStyle };
/** The highlighted spans in order; `and`, `or` and `not` are marked where the grammar reads them as operators. */
export function highlights(tokens: QueryToken[]): Highlight[] {
  return tokens.flatMap((token): Highlight[] => {
    const span = (style: HighlightStyle, from = token.from, to = token.to) => (from < to ? [{ from, to, style }] : []);
    if (token.unterminated) return span('invalid');
    switch (token.kind) {
      case 'filter':
        return [...span('field', token.from, token.valueFrom), ...span('value', token.valueFrom)];
      case 'and':
      case 'or':
      case 'not':
        return span('operator');
      case 'left':
      case 'right':
        return span('paren');
      default:
        return token.filter ? span('field') : token.quoted ? span('phrase') : token.regex ? span('regex') : [];
    }
  });
}

/** True when the query matches case (`case:yes`), as a search reference records it. */
export const matchesCase = (tokens: QueryToken[]) =>
  tokens.some((token) => token.kind === 'filter' && !token.negated && token.filter!.name === 'case' && token.text.toLowerCase() === 'yes');

/** The tokens outside parentheses, without the parentheses. */
export const topLevel = (tokens: QueryToken[]) =>
  tokens.filter((token) => token.depth === 0 && token.kind !== 'left' && token.kind !== 'right');

const unionFilter = (token: QueryToken) => token.kind === 'filter' && !token.negated && token.filter!.role === 'scope';
/** The indexes of the alternatives when the tokens from start to end are `a or b or …` of positive scope filters at one depth. */
function alternatives(tokens: QueryToken[], start: number, end: number) {
  if (end - start < 3 || (end - start) % 2 === 0) return undefined;
  const found: number[] = [];
  for (let index = start; index < end; index++) {
    const token = tokens[index];
    if ((index - start) % 2 === 1 ? token.kind !== 'or' : !unionFilter(token) || token.depth !== tokens[start].depth) return undefined;
    if ((index - start) % 2 === 0) found.push(index);
  }
  return found;
}

/** A union of positive scope filters joined by `or`: its tokens, parentheses included, and its filters. */
export type ScopeUnion = { from: number; to: number; tokens: QueryToken[]; filters: QueryToken[]; whole: boolean };
/**
 * The unions of scope filters as the Gateway takes them out: groups outside parentheses such as `(repo:a or org:b)`, which hold no
 * other parenthesis, or the whole text `repo:a or repo:b`.
 */
export function scopeUnions(tokens: QueryToken[]): ScopeUnion[] {
  const whole = alternatives(tokens, 0, tokens.length);
  if (whole)
    return [{ from: tokens[0].from, to: tokens[tokens.length - 1].to, tokens, filters: whole.map((index) => tokens[index]), whole: true }];
  const unions: ScopeUnion[] = [];
  let open = -1;
  for (const [index, token] of tokens.entries()) {
    if (token.kind === 'left') open = index;
    else if (token.kind === 'right') {
      const found = open >= 0 && tokens[open].depth === 0 ? alternatives(tokens, open + 1, index) : undefined;
      if (found)
        unions.push({
          from: tokens[open].from,
          to: token.to,
          tokens: tokens.slice(open, index + 1),
          filters: found.map((position) => tokens[position]),
          whole: false,
        });
      open = -1;
    }
  }
  return unions;
}

/** True when the tokens are one union of scope filters without parentheses, `repo:a or org:b`, which the Gateway takes out as one filter. */
export const wholeUnion = (tokens: QueryToken[]) => !!alternatives(tokens, 0, tokens.length);

/**
 * The Gateway's filters around OR (`CodeQueryParser.Hoist`): a run of filters that leads the first alternative of a top-level `or`, or
 * trails its last, joins the whole expression by `and`, as in `lang:go retry OR backoff`. The run holds filters of any kind but
 * `content:` and `kind:`, and unions of scope filters, each possibly after `not` and joined side by side or by one `and`. A run that is
 * all of its alternative stays in it (`lang:go OR lang:rust`), and so does a run with a `sym:` beside a `kind:` of its alternative.
 * Where the leading run ends, the expression between the runs starts and ends, and the trailing run starts; undefined when no run joins.
 */
export function hoist(tokens: QueryToken[]): { lead: number; start: number; end: number; trail: number } | undefined {
  const unions = new Map(
    scopeUnions(tokens)
      .filter((union) => !union.whole)
      .map((union) => [tokens.indexOf(union.tokens[0]), tokens.indexOf(union.tokens.at(-1)!)]),
  );
  const closing = new Map([...unions].map(([open, close]) => [close, open]));
  const filter = (index: number) => tokens[index]?.kind === 'filter' && !['content', 'kind'].includes(tokens[index].filter!.name);
  const kind = (index: number) =>
    index >= 0 &&
    index < tokens.length &&
    ((tokens[index].kind === 'filter' && tokens[index].filter!.name === 'kind') ||
      (tokens[index].kind === 'not' && tokens[index + 1]?.kind === 'filter' && tokens[index + 1].filter!.name === 'kind'));
  const symbols = (from: number, to: number) =>
    tokens.slice(from, to).some((token) => token.kind === 'filter' && token.filter!.name === 'sym');
  // The number of tokens of the filter or union starting at the index, a not before it included; 0 for any other clause.
  const leading = (index: number) => {
    const at = tokens[index].kind === 'not' ? index + 1 : index;
    if (at === tokens.length) return 0;
    if (filter(at)) return at - index + 1;
    const close = unions.get(at);
    return close === undefined ? 0 : close - index + 1;
  };
  // The number of tokens of the filter or union ending at the index, a not before it included; 0 for any other clause.
  const trailing = (index: number) => {
    let first = filter(index) ? index : (closing.get(index) ?? -1);
    if (first < 0) return 0;
    if (first > 0 && tokens[first - 1].kind === 'not') first--;
    return index - first + 1;
  };
  let lead = 0,
    index = 0;
  while (index < tokens.length) {
    if (tokens[index].kind === 'and') {
      if (index > 0 && tokens[index - 1].kind === 'and') break;
      index++;
      continue;
    }
    const width = leading(index);
    if (width === 0) break;
    lead = index += width;
  }
  let start = lead < tokens.length && tokens[lead].kind === 'and' ? lead + 1 : lead;
  if (start === tokens.length || ['or', 'right', 'and'].includes(tokens[start].kind) || (kind(index) && symbols(0, lead))) lead = start = 0;
  let trail = tokens.length;
  index = tokens.length;
  while (index > start) {
    if (tokens[index - 1].kind === 'and') {
      if (index < tokens.length && tokens[index].kind === 'and') break;
      index--;
      continue;
    }
    const width = trailing(index - 1);
    if (width === 0 || index - width < start) break;
    trail = index -= width;
  }
  let end = trail > start && tokens[trail - 1].kind === 'and' ? trail - 1 : trail;
  if (
    end === start ||
    ['or', 'not', 'left', 'and'].includes(tokens[end - 1].kind) ||
    (index > start && kind(index - 1) && symbols(trail, tokens.length))
  )
    end = trail = tokens.length;
  if (lead === 0 && trail === tokens.length) return undefined;
  return tokens.slice(start, end).some((token) => token.kind === 'or' && token.depth === 0) ? { lead, start, end, trail } : undefined;
}

/** True when the top level of the text is an `or` of search terms, other than a union of scope filters. */
export const topLevelOr = (tokens: QueryToken[]) => !wholeUnion(tokens) && tokens.some((token) => token.kind === 'or' && token.depth === 0);

/** A filter outside parentheses with its value; a `not` directly before it negates it and belongs to its span. */
export type TopFilter = { from: number; to: number; name: string; value: string; negated: boolean; role: string };
/**
 * The filters that apply to the whole query, as the Gateway reads them: those outside parentheses, except those of a whole-text union.
 * When the top level is an `or`, only the filters of a run around it ({@link hoist}) and the modifiers and options apply to the whole
 * query; another filter belongs to its alternative.
 */
export function topFilters(tokens: QueryToken[]): TopFilter[] {
  if (wholeUnion(tokens)) return [];
  const runs = topLevelOr(tokens) ? (hoist(tokens) ?? { lead: 0, trail: tokens.length }) : { lead: tokens.length, trail: tokens.length };
  return tokens.flatMap((token, index): TopFilter[] => {
    if (token.kind !== 'filter' || token.depth !== 0 || !token.text) return [];
    if (index >= runs.lead && index < runs.trail && token.filter!.role !== 'modifier' && token.filter!.role !== 'option') return [];
    const before = tokens[index - 1];
    const not = !token.negated && before?.kind === 'not' && before.depth === 0;
    return [
      {
        from: not ? before.from : token.from,
        to: token.to,
        name: token.filter!.name,
        value: token.text,
        negated: token.negated || not,
        role: token.filter!.role,
      },
    ];
  });
}

const fileFilters = ['file', 'language'];
/** A scope or file filter, or a union of scope filters as one qualifier, with its source span. */
export type Qualifier = { from: number; to: number; scope: boolean; union: boolean };
/** The scope and file filters outside parentheses and the unions of scope filters, in order: what Clear scope removes and the Filters button counts. */
export function scopeQualifiers(tokens: QueryToken[]): Qualifier[] {
  return [
    ...topFilters(tokens)
      .filter((filter) => filter.role === 'scope' || fileFilters.includes(filter.name))
      .map((filter) => ({ from: filter.from, to: filter.to, scope: filter.role === 'scope', union: false })),
    ...scopeUnions(tokens).map((union) => ({ from: union.from, to: union.to, scope: true, union: true })),
  ].sort((left, right) => left.from - right.from);
}
