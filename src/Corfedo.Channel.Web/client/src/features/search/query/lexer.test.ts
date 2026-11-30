import { describe, expect, it } from 'vitest';
import { readQuery, writeFilter } from './lexer';

// Each case is a rule of the Gateway's QueryLexer and of how its parser reads operators (CodeQueryParser.Operators), read from their
// source and from QueryLexerTests and CodeQueryGrammarTests; the tokens are written here by hand, not generated from them.
const read = (text: string) => readQuery(text).map((token) => `${token.kind}@${token.depth} ${text.slice(token.from, token.to)}`);
const kinds = (text: string) => readQuery(text).map((token) => `${token.negated ? '-' : ''}${token.kind}`);

describe('query lexer', () => {
  it('opens and closes groups with parentheses at the start of a token, a closing one counting inside its group', () => {
    expect(read('(a (b) c)')).toEqual(['left@0 (', 'term@1 a', 'left@1 (', 'term@2 b', 'right@2 )', 'term@1 c', 'right@1 )']);
    expect(read('(a)(lang:go) x')).toEqual(['left@0 (', 'term@1 a', 'right@1 )', 'left@0 (', 'filter@1 lang:go', 'right@1 )', 'term@0 x']);
    expect(read('(repo:a or repo:b)(repo:c or repo:d)')).toEqual([
      'left@0 (',
      'filter@1 repo:a',
      'or@1 or',
      'filter@1 repo:b',
      'right@1 )',
      'left@0 (',
      'filter@1 repo:c',
      'or@1 or',
      'filter@1 repo:d',
      'right@1 )',
    ]);
    expect(read(') a')).toEqual(['right@0 )', 'term@0 a']);
  });
  it('keeps parentheses inside a word, and ends a word in a group at a closing parenthesis it did not open', () => {
    expect(read('foo(bar) x)')).toEqual(['term@0 foo(bar)', 'term@0 x)']);
    expect(read('(foo(bar) x)')).toEqual(['left@0 (', 'term@1 foo(bar)', 'term@1 x', 'right@1 )']);
    expect(read('depends_on:maven/a:b@[1.0,2.0) (x)')).toEqual([
      'filter@0 depends_on:maven/a:b@[1.0,2.0)',
      'left@0 (',
      'term@1 x',
      'right@1 )',
    ]);
    expect(read('(file:[)] x)')).toEqual(['left@0 (', 'filter@1 file:[)]', 'term@1 x', 'right@1 )']);
  });
  it('reads "…" phrases with their escapes, and ends a word at a quote', () => {
    expect(readQuery('"a \\"b\\" \\\\ c"')[0]).toMatchObject({ kind: 'term', quoted: true, text: 'a "b" \\ c' });
    expect(readQuery('"eng\\Versions.props"')[0].text).toBe('eng\\Versions.props');
    expect(readQuery('"a\\\\" b').map((token) => token.text)).toEqual(['a\\', 'b']);
    expect(read('a"b c" d')).toEqual(['term@0 a', 'term@0 "b c"', 'term@0 d']);
    expect(readQuery('"open x')).toMatchObject([
      { kind: 'term', unterminated: true, text: '"open' },
      { kind: 'term', text: 'x' },
    ]);
  });
  it('reads single quotes as part of words, with or without a minus before them', () => {
    expect(read("'retry policy' what's 'static impl<'a> ('x')")).toEqual([
      "term@0 'retry",
      "term@0 policy'",
      "term@0 what's",
      "term@0 'static",
      "term@0 impl<'a>",
      'left@0 (',
      "term@1 'x'",
      'right@1 )',
    ]);
    expect(read("retry -'backoff'")).toEqual(['term@0 retry', "term@0 -'backoff'"]);
    expect(read("('retry policy') x")).toEqual(['left@0 (', "term@1 'retry", "term@1 policy'", 'right@1 )', 'term@0 x']);
    expect(readQuery("'it\\'s' \"a b\"").map((token) => [token.text, token.quoted])).toEqual([
      ["'it\\'s'", false],
      ['a b', true],
    ]);
  });
  it('reads /…/ ending at a slash before whitespace, a closing parenthesis or the end', () => {
    expect(read('/fn spawn/ /a[/]b/) /usr/lib /x')).toEqual([
      'term@0 /fn spawn/',
      'term@0 /a[/]b/',
      'right@0 )',
      'term@0 /usr/lib',
      'term@0 /x',
    ]);
    expect(readQuery('/fn spawn/ /a\\/b/').map((token) => [token.regex, token.text])).toEqual([
      [true, 'fn spawn'],
      [true, 'a/b'],
    ]);
  });
  it('ends a regex with an unclosed character class at its first closing slash, and a slash word without one at whitespace', () => {
    expect(readQuery('/[/ foo').map((token) => [token.regex, token.text])).toEqual([
      [true, '['],
      [false, 'foo'],
    ]);
    expect(read('/[a-z/ lang:rust')).toEqual(['term@0 /[a-z/', 'filter@0 lang:rust']);
    expect(readQuery('/[^/ ]+\\.rs/ x').map((token) => [token.regex, token.text])).toEqual([
      [true, '[^/ ]+\\.rs'],
      [false, 'x'],
    ]);
    expect(readQuery('/a[b c').map((token) => [token.regex, token.text])).toEqual([
      [false, '/a[b'],
      [false, 'c'],
    ]);
    expect(read('/a[b c]d e')).toEqual(['term@0 /a[b c]d', 'term@0 e']);
    expect(read('file:[a-z lang:rust')).toEqual(['filter@0 file:[a-z', 'filter@0 lang:rust']);
  });
  it('starts a filter at a known name, two or more letters in any case and one-letter aliases in lowercase', () => {
    expect(read('C:\\Users\\x Lang:go F:x f:x rev:main')).toEqual([
      'term@0 C:\\Users\\x',
      'filter@0 Lang:go',
      'term@0 F:x',
      'filter@0 f:x',
      'term@0 rev:main',
    ]);
    expect(readQuery('Lang:go -repo:docs')).toMatchObject([
      { filter: { name: 'language', role: 'node' }, text: 'go', valueFrom: 5, negated: false },
      { filter: { name: 'repo', role: 'scope' }, text: 'docs', negated: true },
    ]);
    expect(readQuery('repo: x')[0]).toMatchObject({ kind: 'term', filter: { name: 'repo' } });
    // Words are passed on as written: names that are no filter stay words.
    expect(kinds('C:\\Users regex:a symbol:Read foo:')).toEqual(['term', 'term', 'term', 'term']);
  });
  it('reads quoted, regex and regex-word filter values as the Gateway does', () => {
    expect(readQuery('context:"Back end" x')[0]).toMatchObject({ kind: 'filter', quoted: true, text: 'Back end', valueFrom: 8 });
    expect(read('context:"Back end x')).toEqual(['filter@0 context:"Back end x']);
    expect(readQuery('context:"Back')[0]).toMatchObject({ unterminated: true, to: 13 });
    expect(read('content:/a repo:^x$ b/ foo')).toEqual(['filter@0 content:/a repo:^x$ b/', 'term@0 foo']);
    expect(readQuery('content:/a b/')[0]).toMatchObject({ regex: true, text: 'a b' });
    expect(read('file:foo\\ bar baz')).toEqual(['filter@0 file:foo\\ bar', 'term@0 baz']);
    expect(read('lang:foo\\ bar')).toEqual(['filter@0 lang:foo\\', 'term@0 bar']);
  });
  it('negates a filter, a phrase, a regex or a group directly after a minus, and keeps a minus before a word in the word', () => {
    const text = '-"a b" -/c d/ -(e) -f -/g -\'h i\'';
    expect(
      readQuery(text).map((token) => `${token.kind}@${token.depth} ${text.slice(token.from, token.to)} ${token.negated ? '-' : '+'}`),
    ).toEqual([
      'term@0 -"a b" -',
      'term@0 -/c d/ -',
      'left@0 -( -',
      'term@1 e +',
      'right@1 ) +',
      'term@0 -f +',
      'term@0 -/g +',
      "term@0 -'h +",
      "term@0 i' +",
    ]);
    expect(readQuery('-"a b" -/c d/').map((token) => token.text)).toEqual(['a b', 'c d']);
    expect(kinds('retry -file:test -lang:go -sym:^Test -content:mock')).toEqual(['term', '-filter', '-filter', '-filter', '-filter']);
    expect(read('retry -backoff --force - -x -/api/v1')).toEqual([
      'term@0 retry',
      'term@0 -backoff',
      'term@0 --force',
      'term@0 -',
      'term@0 -x',
      'term@0 -/api/v1',
    ]);
    // An unterminated phrase is not negated: the minus is a word of its own.
    expect(read('-"open x')).toEqual(['term@0 -', 'term@0 "open', 'term@0 x']);
  });
  it('reads uppercase AND, OR and NOT as operators', () => {
    expect(kinds('a OR b c AND d')).toEqual(['term', 'or', 'term', 'term', 'and', 'term']);
    expect(kinds('a b OR NOT c d')).toEqual(['term', 'term', 'or', 'not', 'term', 'term']);
    expect(kinds('retry NOT (backoff jitter)')).toEqual(['term', 'not', 'left', 'term', 'term', 'right']);
  });
  it('reads lowercase and and or as operators only between clauses that are not bare words, and not only before one', () => {
    expect(kinds('retry or backoff')).toEqual(['term', 'term', 'term']);
    expect(kinds('retry and backoff not jitter')).toEqual(['term', 'term', 'term', 'term', 'term']);
    expect(kinds('not retry')).toEqual(['term', 'term']);
    expect(kinds('and retry')).toEqual(['term', 'term']);
    expect(kinds('retry or')).toEqual(['term', 'term']);
    expect(kinds('/a/ or foo')).toEqual(['term', 'term', 'term']);
    expect(kinds('foo or /a/')).toEqual(['term', 'term', 'term']);
    expect(kinds('"retry" or NOT backoff')).toEqual(['term', 'term', 'not', 'term']);
    expect(kinds('"retry" or "backoff"')).toEqual(['term', 'or', 'term']);
    expect(kinds('lang:go or lang:rust')).toEqual(['filter', 'or', 'filter']);
    expect(kinds('(retry backoff) or (jitter delay)')).toEqual(['left', 'term', 'term', 'right', 'or', 'left', 'term', 'term', 'right']);
    expect(kinds('"retry" and -"backoff"')).toEqual(['term', 'and', '-term']);
    expect(kinds('"retry" or not "backoff"')).toEqual(['term', 'or', 'not', 'term']);
    expect(kinds('-file:test or NOT lang:go')).toEqual(['-filter', 'or', 'not', 'filter']);
    expect(kinds('retry not "backoff"')).toEqual(['term', 'not', 'term']);
    expect(kinds('retry not lang:go')).toEqual(['term', 'not', 'filter']);
    expect(kinds('file:main.c char c or (int i and int j)')).toEqual([
      'filter',
      'term',
      'term',
      'term',
      'left',
      'term',
      'term',
      'term',
      'term',
      'term',
      'right',
    ]);
  });
  it('reads every other letter case of and, or and not as a word', () => {
    expect(kinds('"retry" Or /backoff/')).toEqual(['term', 'term', 'term']);
    expect(kinds('lang:go And lang:rust')).toEqual(['filter', 'term', 'filter']);
    expect(kinds('retry Not "backoff"')).toEqual(['term', 'term', 'term']);
    expect(kinds('"retry" or Not "backoff"')).toEqual(['term', 'term', 'term', 'term']);
  });
  it('splits at the whitespace .NET recognizes', () => {
    expect(read('a\u0085b')).toEqual(['term@0 a', 'term@0 b']);
    expect(read('a\uFEFFb')).toEqual(['term@0 a\uFEFFb']);
  });
  it('writes a filter value so the lexer reads it back', () => {
    expect(writeFilter('file', '^app/\\(marketing\\)/x/')).toBe('file:^app/\\(marketing\\)/x/');
    expect(writeFilter('context', 'Back end')).toBe('context:"Back end"');
    const quoted = writeFilter('context', 'say "hi" \\o/');
    expect(quoted).toBe('context:"say \\"hi\\" \\\\o/"');
    expect(readQuery(quoted)[0].text).toBe('say "hi" \\o/');
    expect(writeFilter('org', 'a)b')).toBe('org:a)b');
    expect(writeFilter('org', 'a)b', 1)).toBe('org:"a)b"');
    expect(writeFilter('repo', '')).toBe('repo:""');
    expect(writeFilter('org', 'a(', 1)).toBe('org:"a("');
    expect(writeFilter('repo', '[a')).toBe('repo:"[a"');
    expect(writeFilter('repo', 'a\\')).toBe('repo:"a\\\\"');
  });
});
