/*
 * The search text lexer: a port of the Gateway's `QueryLexer` (Corfedo.Features/Search/Query/QueryLexer.cs) with the same token
 * boundaries and group depth, so highlighting, completion and the page's edits read the text as the Gateway does.
 * A change to a rule in `QueryLexer` changes it here in the same commit. The Gateway alone decides
 * how text runs and reports problems; this lexer carries no messages.
 *
 * Parentheses at the start of a token open and close groups; a closing parenthesis inside a word closes a group only when the word did
 * not open it. "…" is a phrase with Sourcegraph's escapes; a single quote is part of a word. A /…/ ending at a slash before whitespace,
 * a closing parenthesis or the end is a regular expression. A known name before a colon starts a filter; names of two or more letters
 * match in any letter case, one-letter aliases only in lowercase. A - directly before a filter, a phrase, a regex or an opening
 * parenthesis negates it; before a word it is part of the word.
 *
 * The text is read as the Gateway's parser reads it (`CodeQueryParser.Operators`): uppercase AND, OR and NOT are operators; lowercase
 * and and or are operators between two clauses that are not bare words (a phrase, a regex, a filter or a group, possibly negated),
 * lowercase not directly before such a clause; every other spelling and position is a word.
 */

export type FilterRole = 'pattern' | 'node' | 'modifier' | 'scope' | 'option';
export type QueryFilter = { name: string; role: FilterRole };

const filters: { name: string; aliases: string[]; role: FilterRole }[] = [
  { name: 'content', aliases: ['c'], role: 'pattern' },
  { name: 'file', aliases: ['f', 'path'], role: 'node' },
  { name: 'language', aliases: ['lang', 'l'], role: 'node' },
  { name: 'sym', aliases: [], role: 'node' },
  { name: 'kind', aliases: [], role: 'node' },
  { name: 'case', aliases: [], role: 'modifier' },
  { name: 'type', aliases: [], role: 'modifier' },
  { name: 'patterntype', aliases: [], role: 'modifier' },
  { name: 'select', aliases: [], role: 'modifier' },
  { name: 'count', aliases: [], role: 'option' },
  { name: 'timeout', aliases: [], role: 'option' },
  { name: 'repo', aliases: ['r'], role: 'scope' },
  { name: 'org', aliases: [], role: 'scope' },
  { name: 'context', aliases: [], role: 'scope' },
  { name: 'depends_on', aliases: [], role: 'scope' },
  { name: 'affected_by', aliases: [], role: 'scope' },
  { name: 'archived', aliases: [], role: 'scope' },
  { name: 'fork', aliases: [], role: 'scope' },
  { name: 'visibility', aliases: [], role: 'scope' },
];
const byName = new Map(
  filters.flatMap((filter) => [filter.name, ...filter.aliases].map((name) => [name, { name: filter.name, role: filter.role }] as const)),
);

/** The filter a name as typed starts (`Lang` → `language`), or undefined for text that only looks like one, such as `C:\Users`. */
export function findFilter(name: string): QueryFilter | undefined {
  return byName.get(name.length > 1 ? name.toLowerCase() : name);
}

export type TokenKind = 'term' | 'filter' | 'left' | 'right' | 'and' | 'or' | 'not';
export type QueryToken = {
  kind: TokenKind;
  from: number;
  to: number;
  /** The parentheses opened and not yet closed before the token; a closing parenthesis counts inside the group it closes. */
  depth: number;
  /** Term: the literal, the unquoted phrase or the /…/ pattern. Filter: the value, unquoted. Operators: the word as written. */
  text: string;
  regex: boolean;
  quoted: boolean;
  /** Filters: the filter. Terms: the filter a name with a colon and no value starts (`repo:` while typing). */
  filter?: QueryFilter;
  /** A filter, a phrase, a regex or an opening parenthesis written directly after `-`, which belongs to the token. */
  negated: boolean;
  /** Filters: where the value starts, after the colon. */
  valueFrom?: number;
  /** A "…" phrase or quoted value without its closing quote. */
  unterminated: boolean;
};

// .NET's char.IsWhiteSpace: the Unicode space, line and paragraph separators, the control whitespace and U+0085.
const whitespace = /[\p{Zs}\p{Zl}\p{Zp}\t\n\v\f\r\u0085]/u;
const isWhiteSpace = (char: string) => whitespace.test(char);
const isNameChar = (char: string) => /[A-Za-z_]/.test(char);

/** The tokens of search text, with `and`, `or` and `not` as operators only where the grammar reads them so; reading never fails. */
export function readQuery(text: string): QueryToken[] {
  return operators(lex(text));
}

function lex(text: string): QueryToken[] {
  const tokens: QueryToken[] = [];
  let position = 0,
    depth = 0;
  while (true) {
    while (position < text.length && isWhiteSpace(text[position])) position++;
    if (position === text.length) return tokens;
    const token = next(text, position, depth);
    position = token.end;
    if (token.token.kind === 'left') depth++;
    else if (token.token.kind === 'right' && depth > 0) depth--;
    tokens.push(token.token);
  }
}

/**
 * And, or and not as the grammar reads them: uppercase AND, OR and NOT are operators; lowercase and and or between two clauses that are
 * not bare words, and lowercase not directly before such a clause; every other spelling and position is a word.
 */
function operators(tokens: QueryToken[]): QueryToken[] {
  const exact = (token: QueryToken) => token.kind === 'term' && (token.quoted || token.regex);
  const ends = (token: QueryToken) => token.kind === 'right' || token.kind === 'filter' || exact(token);
  // Whether a clause that is not a bare word starts at the index, after any NOT or not before it.
  const starts = (index: number) => {
    while (index < tokens.length && tokens[index].kind === 'not' && (tokens[index].text === 'NOT' || tokens[index].text === 'not')) index++;
    return index < tokens.length && (tokens[index].kind === 'left' || tokens[index].kind === 'filter' || exact(tokens[index]));
  };
  return tokens.map((token, index) => {
    if ((token.kind !== 'and' && token.kind !== 'or' && token.kind !== 'not') || token.text === token.text.toUpperCase()) return token;
    const operator =
      token.text === token.text.toLowerCase() && starts(index + 1) && (token.kind === 'not' || (index > 0 && ends(tokens[index - 1])));
    return operator ? token : { ...token, kind: 'term' };
  });
}

type Read = { token: QueryToken; end: number };
const token = (kind: TokenKind, from: number, to: number, depth: number, fields: Partial<QueryToken> = {}): Read => ({
  token: { kind, from, to, depth, text: '', regex: false, quoted: false, negated: false, unterminated: false, ...fields },
  end: to,
});

function next(text: string, start: number, depth: number, negatedOperands = true): Read {
  let position = start;
  if (negatedOperands && text[position] === '-' && '("/'.includes(text[position + 1] ?? ' ')) {
    const operand = next(text, position + 1, depth, false);
    const { kind, quoted, regex, unterminated } = operand.token;
    if (kind === 'left' || (kind === 'term' && !unterminated && (quoted || regex)))
      return { token: { ...operand.token, from: start, negated: true }, end: operand.end };
  }
  if (text[position] === '(' || text[position] === ')') return token(text[position] === '(' ? 'left' : 'right', start, start + 1, depth);
  if (text[position] === '"') {
    const phrase = quoted(text, position);
    if (phrase) return token('term', start, phrase.end, depth, { text: phrase.value, quoted: true });
    while (position < text.length && !isWhiteSpace(text[position])) position++;
    return token('term', start, position, depth, { text: text.slice(start, position), unterminated: true });
  }
  const negated = text[position] === '-';
  const name = position + (negated ? 1 : 0);
  let end = name;
  while (end < text.length && isNameChar(text[end])) end++;
  if (end > name && end < text.length && text[end] === ':') {
    const filter = findFilter(text.slice(name, end));
    if (filter) {
      position = end + 1;
      if (position === text.length || isWhiteSpace(text[position]) || text[position] === ')')
        return token('term', start, position, depth, { text: text.slice(start, position), filter });
      const fields = { filter, negated, valueFrom: position };
      if (text[position] === '"') {
        const value = quoted(text, position);
        // An unterminated quoted value runs to the end of the text.
        return value
          ? token('filter', start, value.end, depth, { ...fields, text: value.value, quoted: true })
          : token('filter', start, text.length, depth, { ...fields, unterminated: true });
      }
      if (filter.name === 'content') {
        const pattern = regex(text, position);
        if (pattern) return token('filter', start, pattern.end, depth, { ...fields, text: pattern.value, regex: true });
      }
      const value = word(
        text,
        position,
        ['file', 'sym', 'repo'].includes(filter.name) || (filter.name === 'content' && text[position] === '/'),
        depth,
      );
      return token('filter', start, value, depth, { ...fields, text: text.slice(position, value) });
    }
  }
  const pattern = regex(text, position);
  if (pattern) return token('term', start, pattern.end, depth, { text: pattern.value, regex: true });
  const to = word(text, position, text[position] === '/', depth);
  const term = text.slice(start, to);
  const lower = term.toLowerCase();
  return token(lower === 'and' || lower === 'or' || lower === 'not' ? lower : 'term', start, to, depth, { text: term });
}

/** The "…" at the position, or undefined when it is unterminated. */
function quoted(text: string, position: number) {
  let escaped = false;
  for (let index = position + 1; index < text.length; index++) {
    if (!escaped && text[index] === '"') return { value: unquote(text.slice(position, index + 1)), end: index + 1 };
    escaped = !escaped && text[index] === '\\';
  }
  return undefined;
}

/**
 * Sourcegraph's quoted-string escapes: \" and \\ stand for the quote and the backslash, \n, \r and \t for their control characters; any
 * other backslash stays as written.
 */
function unquote(quoted: string) {
  let value = '';
  for (let index = 1; index < quoted.length - 1; index++) {
    const char = quoted[index];
    if (char !== '\\') {
      value += char;
      continue;
    }
    const escaped = quoted[++index];
    if (escaped === '\\' || escaped === '"') value += escaped;
    else if (escaped === 'n') value += '\n';
    else if (escaped === 'r') value += '\r';
    else if (escaped === 't') value += '\t';
    else value += `\\${escaped}`;
  }
  return value;
}

/** The pattern and end of a closed /…/ at the position, or undefined. */
function regex(text: string, position: number) {
  const end = text[position] === '/' ? regexEnd(text, position) : -1;
  if (end < 0) return undefined;
  const value = slashRegex(text.slice(position, end));
  return value === undefined ? undefined : { value, end };
}

/**
 * The position after the slash that closes a /…/ starting at start, or -1: the first slash followed by whitespace, a closing parenthesis
 * or the end, skipping escaped characters and character classes. A class that never closes hides no slash: the regex then runs to its
 * first closing slash.
 */
function regexEnd(text: string, start: number) {
  const end = closingSlash(text, start, true);
  return end >= 0 ? end : closingSlash(text, start, false);
}

function closingSlash(text: string, start: number, classes: boolean) {
  let characterClass = false;
  for (let index = start + 1; index < text.length; index++) {
    const char = text[index];
    if (char === '\\') {
      index++;
      continue;
    }
    if (classes && char === '[') characterClass = true;
    else if (classes && char === ']') characterClass = false;
    else if (
      char === '/' &&
      !characterClass &&
      index > start + 1 &&
      (index + 1 === text.length || isWhiteSpace(text[index + 1]) || text[index + 1] === ')')
    )
      return index + 1;
  }
  return -1;
}

/**
 * The end of a word: whitespace or a quote ends it, and a closing parenthesis inside a group unless the word opened it. Regex words skip
 * escaped characters and character classes. A class that never closes is not skipped, so it cannot take the rest of the query into
 * the word.
 */
function word(text: string, position: number, regex: boolean, depth: number) {
  let embedded = 0,
    characterClass = false;
  while (position < text.length) {
    const char = text[position];
    if (regex && char === '\\' && position + 1 < text.length) {
      position += 2;
      continue;
    }
    if (regex && char === '[') characterClass = characterClass || classCloses(text, position);
    else if (regex && char === ']') characterClass = false;
    if (!characterClass) {
      if (isWhiteSpace(char) || char === '"') break;
      if (char === '(') embedded++;
      else if (char === ')') {
        if (embedded === 0 && depth !== 0) break;
        if (embedded > 0) embedded--;
      }
    }
    position++;
  }
  return position;
}

/** Whether an unescaped ] follows the [ at the position. */
function classCloses(text: string, position: number) {
  for (let index = position + 1; index < text.length; index++) {
    if (text[index] === '\\') index++;
    else if (text[index] === ']') return true;
  }
  return false;
}

/** A word is a regex when it starts and ends with an unescaped slash with at least one character between; \/ is a slash. */
function slashRegex(word: string) {
  if (word.length < 3 || word[0] !== '/' || word[word.length - 1] !== '/') return undefined;
  let pattern = '';
  for (let index = 1; index < word.length - 1; index++) {
    if (word[index] !== '\\') {
      pattern += word[index];
      continue;
    }
    if (index + 1 === word.length - 1) return undefined;
    if (word[++index] !== '/') pattern += '\\';
    pattern += word[index];
  }
  return pattern;
}

/**
 * A filter as written so the lexer reads `value` back at the group depth it is written at, followed by whitespace or, inside a group, by
 * the group's closing parenthesis: unquoted when it reads back whole there, otherwise quoted with the backslash and the quote escaped.
 */
export function writeFilter(name: string, value: string, depth = 0) {
  const plain = `${name}:${value}`;
  // Whatever follows ends the value of a whole read: a regex value's backslash or character class would run on, the class when a ]
  // follows anywhere, and inside a group an unclosed parenthesis would take the group's closing one.
  const read = readQuery(`${'('.repeat(depth)}${plain}${depth ? ')' : ' '} ]`).at(depth);
  if (read?.kind === 'filter' && !read.quoted && read.text === value && read.to === depth + plain.length) return plain;
  return `${name}:"${value.replace(/[\\"]/g, '\\$&')}"`;
}

/** The value part of {@link writeFilter}: the value as written after `name:`. */
export const writeValue = (name: string, value: string, depth = 0) => writeFilter(name, value, depth).slice(name.length + 1);
