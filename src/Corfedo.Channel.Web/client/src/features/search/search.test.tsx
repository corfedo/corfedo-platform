import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { history, undo } from '@codemirror/commands';
import { EditorSelection, EditorState } from '@codemirror/state';
import { completionsAt, wordAt } from './query/completions';
import {
  countsFiles,
  excludedRepositories,
  hasOption,
  lookupWords,
  narrow,
  removeTokens,
  selectedLanguage,
  selectedRepositories,
  selectedValues,
  showsSymbols,
  toggleExcludedRepository,
  toggleLanguage,
  toggleOwner,
  toggleRepository,
  withOneWord,
  withOption,
  withSymbols,
} from './query/edit';
import { sampleInsertion, SyntaxSheet } from './Landing';
import { expandUnitAfter, expandUnitBefore, foldableUnits, foldedUnits, repositoryUnits, selectUnitBefore } from './query/folding';
import { matchingEntries } from './query/History';
import { Highlighted } from './query/Highlighted';
import { QueryMenu, type MenuOption } from './query/QueryMenu';
import { highlights, matchesCase, readQuery, scopeQualifiers, scopeUnions, topFilters } from './query/syntax';
import { decodePreview, previewToken, searchParams } from './url';
import type { BrowserCodeSearchPage, BrowserSession } from '../../api/generated';
import { BrowserError, browserClient } from '../../api/http';
import { SecurityScope } from '../../app/security';
import { searchKeys, searchQuery } from './data/queries';
import { searchSource } from './data/source';
import type { DeclarationTotals, FileResult, HistoryEntry, ScopeExclusion, SearchPage, SearchRequest, Tally } from './model';
import { utf16Ranges } from './ranges';
import { TooltipProvider } from '@/components/ui/tooltip';
import { fileTarget, matchLines, Results, shownChunks, type ResultActions } from './results/Results';
import { countLine, dependencyEntries, exclusionText, ordering } from './results/Toolbar';
import { byCount, Facets } from './results/Facets';
import { coverageItems, coverageLabel, coverageReason } from './results/coverage';
import { nothingSearched, pageNotice } from './results/Notice';
import { dependencyText, nameParts, repositoryTable, severalOwners, shortName } from './repositories';

describe('query syntax', () => {
  it('highlights field names, values, operators as the grammar reads them, phrases, patterns, parentheses and unterminated quotes', () => {
    const text = '-repo:docs "a b" /x+/ OR or lang:c# (sym:Evaluate) repo: "open';
    expect(highlights(readQuery(text)).map((span) => `${span.style} ${text.slice(span.from, span.to)}`)).toEqual([
      'field -repo:',
      'value docs',
      'phrase "a b"',
      'regex /x+/',
      'operator OR',
      'field lang:',
      'value c#',
      'paren (',
      'field sym:',
      'value Evaluate',
      'paren )',
      'field repo:',
      'invalid "open',
    ]);
    const operators = '"a" or -"b" retry or backoff';
    expect(highlights(readQuery(operators)).map((span) => `${span.style} ${operators.slice(span.from, span.to)}`)).toEqual([
      'phrase "a"',
      'operator or',
      'phrase -"b"',
    ]);
  });
  it('reads the unions and filters the Gateway takes out of the text', () => {
    const text = 'x (repo:a or repo:b)(repo:c or repo:d) NOT repo:e not lang:go -file:t (lang:rust or lang:go)';
    const tokens = readQuery(text);
    expect(scopeUnions(tokens).map((union) => text.slice(union.from, union.to))).toEqual(['(repo:a or repo:b)', '(repo:c or repo:d)']);
    expect(topFilters(tokens).map((filter) => [text.slice(filter.from, filter.to), filter.negated])).toEqual([
      ['NOT repo:e', true],
      ['not lang:go', true],
      ['-file:t', true],
    ]);
    expect(scopeQualifiers(tokens).map((qualifier) => text.slice(qualifier.from, qualifier.to))).toEqual([
      '(repo:a or repo:b)',
      '(repo:c or repo:d)',
      'NOT repo:e',
      'not lang:go',
      '-file:t',
    ]);
    expect(scopeUnions(readQuery('repo:a OR org:b'))).toMatchObject([{ whole: true }]);
    expect(topFilters(readQuery('repo:a OR org:b'))).toEqual([]);
    expect(scopeUnions(readQuery('((repo:a or repo:b))'))).toEqual([]);
  });
  // CodeQueryGrammarTests' filters around a top-level OR: a run of filters that leads or trails it applies to the whole query.
  it('reads the filters around a top-level or that apply to the whole query', () => {
    const whole = (text: string) => topFilters(readQuery(text)).map((filter) => text.slice(filter.from, filter.to));
    expect(whole('lang:go retry OR backoff')).toEqual(['lang:go']);
    expect(whole('retry OR backoff lang:go')).toEqual(['lang:go']);
    expect(whole('lang:go -file:test retry OR backoff NOT kind:class')).toEqual(['lang:go', '-file:test']);
    expect(whole('lang:go AND retry OR backoff')).toEqual(['lang:go']);
    expect(whole('"retry" or "backoff" lang:go')).toEqual(['lang:go']);
    expect(whole('lang:go retry OR (backoff "jitter")')).toEqual(['lang:go']);
    expect(whole('lang:go retry OR lang:rust')).toEqual(['lang:go']);
    expect(whole('retry lang:go OR backoff')).toEqual([]);
    expect(whole('lang:go OR lang:rust')).toEqual([]);
    expect(whole('content:retry foo OR bar')).toEqual([]);
    expect(whole('case:yes count:5 retry OR backoff')).toEqual(['case:yes', 'count:5']);
    expect(whole('lang:go retry OR backoff kind:class')).toEqual(['lang:go']);
    expect(whole('kind:class sym:Policy retry OR backoff')).toEqual([]);
    expect(whole('retry OR sym:Backoff kind:class')).toEqual([]);
    expect(whole('repo:app AND retry OR backoff')).toEqual(['repo:app']);
    expect(whole('lang:go AND retry OR backoff AND lang:rust')).toEqual(['lang:go', 'lang:rust']);
    // Lowercase or between bare words is a word, so its filters apply to the whole query.
    expect(whole('retry lang:go or backoff')).toEqual(['lang:go']);
  });
  it('asks for the tally of file, path and repository results with files, not of symbols or repository names', () => {
    expect(countsFiles(readQuery('retry lang:go'))).toBe(true);
    expect(countsFiles(readQuery('retry type:path'))).toBe(true);
    expect(countsFiles(readQuery('retry select:repo'))).toBe(true);
    expect(countsFiles(readQuery('retry TYPE:Symbol'))).toBe(false);
    expect(countsFiles(readQuery('retry select:symbol.function'))).toBe(false);
    expect(countsFiles(readQuery('acme type:repo'))).toBe(false);
  });
  it('reads case matching from case:yes only', () => {
    expect(matchesCase(readQuery('Retry case:yes'))).toBe(true);
    expect(matchesCase(readQuery('Retry CASE:YES'))).toBe(true);
    expect(matchesCase(readQuery('Retry case:no'))).toBe(false);
    expect(matchesCase(readQuery('Retry -case:yes'))).toBe(false);
    expect(matchesCase(readQuery('depends_on:nuget/Npgsql'))).toBe(false);
  });
});

describe('URL state', () => {
  it('keeps valid entries, drops invalid ones and round-trips previews', () => {
    const token = previewToken({ kind: 'source', repositoryId: '1041', path: 'src/ł.cs', lines: [3, 9] });
    expect(decodePreview(token)).toEqual({ kind: 'source', repositoryId: '1041', path: 'src/ł.cs', lines: [3, 9] });
    expect(decodePreview(previewToken({ kind: 'repository', repositoryId: '7' }))).toEqual({ kind: 'repository', repositoryId: '7' });
    const commit = 'c'.repeat(40);
    expect(decodePreview(previewToken({ kind: 'directory', repositoryId: '7', path: 'src/app', commit }))).toEqual({
      kind: 'directory',
      repositoryId: '7',
      path: 'src/app',
      commit,
    });
    expect(decodePreview(previewToken({ kind: 'directory', repositoryId: '7', path: '' }))).toEqual({
      kind: 'directory',
      repositoryId: '7',
      path: '',
    });
    expect(searchParams({ q: '123', mode: 'grep', case: '1', page: 'abc', preview: 'source.e30', scope: 'r.1' })).toEqual({
      q: '123',
      page: 'abc',
      preview: undefined,
    });
  });
});

describe('scope edits', () => {
  it('selects repositories exactly, as one alternation, and excludes them', () => {
    const one = toggleRepository('retry "a  b"', 'acme/pricing-core');
    expect(one).toBe('retry "a  b" repo:^acme/pricing-core$');
    const two = toggleRepository(one, 'acme/checkout-api');
    expect(two).toBe('retry "a  b" repo:^acme/pricing-core$|^acme/checkout-api$');
    expect(selectedRepositories(readQuery(two))).toEqual(new Set(['acme/pricing-core', 'acme/checkout-api']));
    expect(toggleRepository(two, 'acme/pricing-core')).toBe('retry "a  b" repo:^acme/checkout-api$');
    expect(toggleExcludedRepository(two, 'acme/checkout-api')).toBe('retry "a  b" repo:^acme/pricing-core$ -repo:^acme/checkout-api$');
    expect(selectedRepositories(readQuery('repo:acme'))).toEqual(new Set());
  });
  it('narrows to a directory in place of the previous repository and directory', () => {
    const within = narrow('discount repo:acme file:\\.cs$', { kind: 'directory', repository: 'acme/pricing-core', path: 'src/Pricing' });
    expect(within).toBe('discount repo:acme file:\\.cs$ repo:^acme/pricing-core$ file:^src/Pricing/');
    expect(narrow(within, { kind: 'directory', repository: 'acme/ledger', path: 'my dir' })).toBe(
      'discount repo:acme file:\\.cs$ repo:^acme/ledger$ file:"^my dir/"',
    );
    expect(narrow(within, { kind: 'directory', repository: 'acme/ledger', path: '.' })).toBe(
      'discount repo:acme file:\\.cs$ repo:^acme/ledger$',
    );
    const grouped = '(file:a or file:b) lang:go';
    expect(scopeQualifiers(readQuery(grouped)).map((qualifier) => grouped.slice(qualifier.from, qualifier.to))).toEqual(['lang:go']);
  });
  it('reads groups, patterns and negations as the Gateway does', () => {
    const adjacent = '(repo:a or repo:b)(repo:c or repo:d) x';
    expect(removeTokens(adjacent, scopeQualifiers(readQuery(adjacent)))).toBe('x');
    const pattern = 'content:/a repo:^x$ lang:go b/ foo';
    expect(removeTokens(pattern, scopeQualifiers(readQuery(pattern)))).toBe(pattern);
    expect(narrow(pattern, { kind: 'repository', repository: 'acme/a' })).toBe(`${pattern} repo:^acme/a$`);
    expect(toggleLanguage(pattern, 'rust')).toBe(`${pattern} lang:rust`);
    expect(removeTokens('NOT repo:a foo', scopeQualifiers(readQuery('NOT repo:a foo')))).toBe('foo');
    expect(selectedRepositories(readQuery('NOT repo:^a$ foo'))).toEqual(new Set());
    expect(excludedRepositories(readQuery('NOT repo:^a$ foo'))).toEqual(new Set(['a']));
    expect(toggleExcludedRepository('NOT repo:^a$ foo', 'a')).toBe('foo');
    expect(selectedLanguage(readQuery('not lang:go foo'))).toBeUndefined();
  });
  it('writes directories so the Gateway reads them back', () => {
    expect(narrow('x', { kind: 'directory', repository: 'acme/web', path: 'app/(marketing)/x' })).toBe(
      'x repo:^acme/web$ file:^app/\\(marketing\\)/x/',
    );
  });
  it('removes filters', () => {
    expect(removeTokens('a org:acme b', readQuery('a org:acme b').slice(1, 2))).toBe('a b');
    const qualifiers = scopeQualifiers(readQuery('retry (repo:a or org:b) lang:go'));
    expect(qualifiers.map((qualifier) => qualifier.union)).toEqual([true, false]);
    expect(removeTokens('retry (repo:a or org:b) lang:go', qualifiers)).toBe('retry');
  });
  it('adds filters beside a top-level or where the Gateway applies them to the whole query, and parenthesizes the rest elsewhere', () => {
    expect(toggleRepository('foo OR bar', 'acme/x')).toBe('foo OR bar repo:^acme/x$');
    expect(toggleLanguage('/foo/ or bar', 'go')).toBe('/foo/ or bar lang:go');
    expect(selectedLanguage(readQuery('retry or backoff lang:go'))).toBe('go');
    expect(toggleLanguage('retry or backoff lang:go', 'rust')).toBe('retry or backoff lang:rust');
    expect(removeTokens('repo:^x$ foo OR bar lang:go', scopeQualifiers(readQuery('repo:^x$ foo OR bar lang:go')))).toBe('foo OR bar');
    expect(toggleLanguage('foo OR (bar baz)', 'go')).toBe('foo OR (bar baz) lang:go');
    expect(toggleLanguage('foo or (bar baz)', 'go')).toBe('foo or (bar baz) lang:go');
    expect(toggleRepository('case:yes foo OR lang:rust', 'acme/x')).toBe('(foo OR lang:rust) case:yes repo:^acme/x$');
    expect(toggleOwner(toggleOwner('foo OR bar', 'a'), 'b')).toBe('foo OR bar (org:a or org:b)');
    const operands = 'lang:go or lang:rust';
    expect(scopeQualifiers(readQuery(operands))).toEqual([]);
    expect(selectedLanguage(readQuery('foo lang:go OR bar'))).toBeUndefined();
    expect(toggleLanguage(operands, 'python')).toBe('(lang:go or lang:rust) lang:python');
    expect(narrow(operands, { kind: 'repository', repository: 'acme/x' })).toBe('(lang:go or lang:rust) repo:^acme/x$');
  });
  it('edits a whole-text union of scope filters as one filter', () => {
    expect(selectedRepositories(readQuery('repo:^a$ or repo:^b$'))).toEqual(new Set(['a', 'b']));
    expect(toggleRepository('repo:^a$ or repo:^b$', 'c')).toBe('repo:^a$|^b$|^c$');
    expect(toggleRepository('x (repo:^a$ or repo:^b$)', 'a')).toBe('x repo:^b$');
    expect(toggleLanguage('repo:^a$ or org:acme', 'go')).toBe('(repo:^a$ or org:acme) lang:go');
  });
  it('selects several owners as one union, since a repository has one owner', () => {
    const one = toggleOwner('retry', 'acme');
    expect(one).toBe('retry org:acme');
    const two = toggleOwner(one, 'globex');
    expect(two).toBe('retry (org:acme or org:globex)');
    expect(selectedValues(readQuery(two), 'org')).toEqual(new Set(['acme', 'globex']));
    expect(toggleOwner(two, 'acme')).toBe('retry org:globex');
    expect(toggleOwner('retry org:acme org:globex', 'initech')).toBe('retry (org:acme or org:globex or org:initech)');
  });
  it('removes a selected owner whatever its case, as the facets compare owners', () => {
    expect(toggleOwner('retry org:Acme', 'acme')).toBe('retry');
    expect(toggleOwner('retry (org:acme or org:globex)', 'Acme')).toBe('retry org:globex');
  });
  it('selects one language, replacing the previous one and removing the selected one', () => {
    const go = toggleLanguage('retry Lang:Go repo:acme', 'csharp');
    expect(go).toBe('retry lang:csharp repo:acme');
    expect(selectedLanguage(readQuery(go))).toBe('csharp');
    expect(toggleLanguage(go, 'csharp')).toBe('retry repo:acme');
  });
  it('reads a language alias as the language it names', () => {
    expect(selectedLanguage(readQuery('retry lang:txt'))).toBe('text');
    expect(toggleLanguage('retry lang:TS', 'typescript')).toBe('retry');
    expect(selectedLanguage(readQuery('retry lang:klingon'))).toBe('klingon');
  });
  it('switches between code and symbol results through type:symbol', () => {
    expect(withSymbols('Evaluate lang:go', true)).toBe('Evaluate lang:go type:symbol');
    expect(showsSymbols(readQuery('Evaluate TYPE:Symbol'))).toBe(true);
    expect(withSymbols('Evaluate type:symbol lang:go', false)).toBe('Evaluate lang:go');
    expect(withSymbols('Evaluate type:symbol', true)).toBe('Evaluate type:symbol');
    expect(withSymbols('Evaluate type:path', false)).toBe('Evaluate type:path');
  });
  it("writes the options of the field's toggles into the text and reads them back", () => {
    const matchCase = { name: 'case', value: 'yes' } as const,
      pattern = { name: 'patterntype', value: 'regexp' } as const;
    expect(withOption('', matchCase, true)).toBe('case:yes');
    expect(withOption('retry backoff', matchCase, true)).toBe('retry backoff case:yes');
    expect(withOption('retry case:no lang:go', matchCase, true)).toBe('retry case:yes lang:go');
    expect(withOption('retry OR backoff', pattern, true)).toBe('retry OR backoff patterntype:regexp');
    expect(withOption('retry CASE:Yes lang:go', matchCase, false)).toBe('retry lang:go');
    expect(withOption('retry case:no', matchCase, false)).toBe('retry case:no');
    expect(hasOption(readQuery('retry Case:YES'), matchCase)).toBe(true);
    expect(hasOption(readQuery('retry case:no patterntype:literal'), matchCase)).toBe(false);
    expect(hasOption(readQuery('retry patterntype:regexp'), pattern)).toBe(true);
    expect(hasOption(readQuery('retry patterntype:literal'), pattern)).toBe(false);
  });
});

describe('landing', () => {
  it("puts a filter's name in the field for a filter sample and the sample itself otherwise", () => {
    expect(['repo:', 'lang:rust', '-file:tests', 'retry policy', '"exact phrase"', 'a OR b'].map(sampleInsertion)).toEqual([
      'repo:',
      'lang:',
      '-file:',
      'retry policy',
      '"exact phrase"',
      'a OR b',
    ]);
  });
  it('shows the syntax samples, the examples it is given and All filters, and leaves the examples out when there are none', () => {
    const sheet = (examples?: { title: string; query: string }[]) =>
      renderToStaticMarkup(<SyntaxSheet examples={examples} onExample={() => {}} onInsert={() => {}} onTips={() => {}} />);
    const shown = sheet([{ title: 'Find retry handling', query: 'retry depends_on:nuget/Npgsql -file:tests' }]);
    for (const text of [
      'Match',
      'In files',
      'In repositories',
      'Examples',
      'Put repo: in the search field',
      'Put retry policy in the search field',
      'Use query: Find retry handling',
      'nuget/Npgsql',
      'All filters',
    ])
      expect(shown).toContain(text);
    expect(sheet([])).not.toContain('Examples');
    expect(sheet([])).toContain('All filters');
    expect(sheet(undefined)).toContain('animate-pulse');
  });
});

describe('page edits', () => {
  it('reads exclusions and lookup words, and keeps filters when one word replaces the words', () => {
    expect(excludedRepositories(readQuery('a -repo:^x$ -repo:^y$|^z$ -repo:docs repo:^w$'))).toEqual(new Set(['x', 'y', 'z']));
    expect(lookupWords(readQuery('discount policy "rate limit" lang:go type:symbol'))).toEqual(['discount', 'policy', 'rate', 'limit']);
    expect(withOneWord('discount policy lang:go type:symbol', 'policy')).toBe('policy lang:go type:symbol');
  });
  it('includes an excluded repository again by removing its exclusion', () => {
    const excluded = toggleExcludedRepository('retry', 'acme/docs');
    expect(excluded).toBe('retry -repo:^acme/docs$');
    expect(toggleExcludedRepository(excluded, 'acme/docs')).toBe('retry');
    expect(narrow(excluded, { kind: 'exclude', repository: 'acme/docs' })).toBe(excluded);
  });
});

describe('completions', () => {
  const values = vi.fn(async (field: string, prefix: string) =>
    field === 'repo'
      ? [{ label: 'acme/pricing-core' }]
      : field === 'context'
        ? [{ label: 'Back end' }]
        : field === 'org' && 'acme'.startsWith(prefix)
          ? [{ label: 'acme', detail: '12 repositories' }]
          : field === 'depends_on'
            ? [{ label: 'npm/', partial: true }, { label: 'npm/react' }]
            : [],
  );
  const complete = (text: string, explicit = false, cursor = text.length) =>
    completionsAt(text, cursor, explicit, values, new AbortController().signal);
  const labels = async (text: string, explicit = false) => (await complete(text, explicit))?.items.map((item) => item.label);

  it('finds the word at the cursor between spaces and parentheses', () => {
    expect(wordAt('a (repo:x) b', 8)).toEqual({ from: 3, to: 9, before: 'repo:' });
  });
  it('reads the word at the cursor as the lexer reads its token', async () => {
    expect(wordAt('retry foo(re', 12)).toEqual({ from: 6, to: 12, before: 'foo(re' });
    expect(await labels('retry foo(re')).toBeUndefined();
    expect(wordAt('a  b', 2)).toEqual({ from: 2, to: 2, before: '' });
    expect(wordAt('context:"Back end" x', 13)).toEqual({ from: 0, to: 18, before: 'context:"Back' });
    // An unterminated quoted value runs to the end of the text, so its word ends at the cursor.
    expect(wordAt('context:"Back end x', 13)).toEqual({ from: 0, to: 13, before: 'context:"Back' });
    expect(await complete('context:"Ba end x', false, 11)).toMatchObject({ items: [{ from: 8, to: 11, insert: '"Back end" ' }] });
  });
  it('offers field names from two letters or on request, negated with a leading minus, without negated options', async () => {
    expect(await labels('retry or')).toEqual(['org:']);
    expect(await complete('retry or')).toMatchObject({
      title: 'Filters matching “or”',
      items: [{ from: 6, to: 8, insert: 'org:', continues: true, field: true }],
    });
    expect(await complete('-re')).toMatchObject({ items: [{ label: '-repo:', detail: 'Exclude: repository', insert: '-repo:' }] });
    expect(await labels('retry o')).toBeUndefined();
    expect(await labels('o', true)).toEqual(['org:']);
    expect(await labels('retry handling')).toBeUndefined();
    expect(await labels('-ty')).toBeUndefined();
  });
  it('completes values: fixed lists, repositories as exact patterns, owners, quoted contexts and partial ecosystems', async () => {
    expect(await complete('lang:ru')).toMatchObject({
      title: 'Language',
      items: [{ label: 'ruby' }, { label: 'rust', detail: 'Rust', from: 5, to: 7, insert: 'rust ', language: 'rust' }],
    });
    expect(await complete('fix repo:pri')).toMatchObject({
      title: 'Repository',
      items: [{ label: 'acme/pricing-core', from: 9, to: 12, insert: '^acme/pricing-core$ ', continues: false, field: false }],
    });
    expect(values).toHaveBeenLastCalledWith('repo', 'pri', expect.anything());
    expect(await complete('-repo:pri')).toMatchObject({ items: [{ insert: '^acme/pricing-core$ ' }] });
    expect(await complete('-org:ac')).toMatchObject({
      title: 'Owner',
      items: [{ label: 'acme', detail: '12 repositories', from: 5, to: 7, insert: 'acme ', continues: false }],
    });
    expect(values).toHaveBeenLastCalledWith('org', 'ac', expect.anything());
    expect(await complete('context:Ba')).toMatchObject({ items: [{ insert: '"Back end" ' }] });
    expect(await complete('depends_on:np')).toMatchObject({
      items: [
        { label: 'npm/', insert: 'npm/', continues: true },
        { label: 'npm/react', insert: 'npm/react ' },
      ],
    });
    expect(await complete('nope:x')).toBeUndefined();
  });
  it('completes languages by label, display name or alias to the label, the one an alias names first', async () => {
    expect(await complete('lang:txt')).toMatchObject({ items: [{ label: 'text', detail: 'Text', insert: 'text ' }] });
    expect(await labels('lang:c#')).toEqual(['csharp']);
    expect(await labels('lang:C+')).toEqual(['cpp']);
    expect((await labels('lang:ts'))?.[0]).toBe('typescript');
    expect(await labels('lang:objective')).toEqual(['objective-c', 'objective-cpp']);
    expect(await labels('lang:')).toHaveLength(80);
  });
  it('keeps the group with a message when a field with value completion has no matching value', async () => {
    expect(await complete('lang:zz')).toEqual({ title: 'Language', items: [], empty: 'No matching values' });
    expect(await complete('affected_by:GHSA-x')).toEqual({ title: 'Security advisory', items: [], empty: 'No matching advisories' });
    expect(await complete('-file:zz')).toEqual({ title: 'File path or directory', items: [], empty: 'No matching paths' });
    expect(await complete('org:zz')).toEqual({ title: 'Owner', items: [], empty: 'No matching owners' });
    expect(await complete('content:zz')).toBeUndefined();
  });
  it('shows an empty completion group as its heading and a line the arrow keys do not reach', () => {
    const markup = (options: MenuOption[]) =>
      renderToStaticMarkup(
        <QueryMenu
          id="menu"
          content={{
            options,
            completionTitle: 'Security advisory',
            completionEmpty: 'No matching advisories',
            repositories: 0,
            failed: false,
          }}
          onActivate={vi.fn()}
          onRemove={vi.fn()}
          onClear={vi.fn()}
          onTips={vi.fn()}
          clearing={false}
          write={{ disabled: false }}
        />,
      );
    const rows = markup([
      { kind: 'submit', text: 'affected_by:x' },
      { kind: 'ask', text: 'affected_by:x' },
    ]);
    expect(rows.match(/role="option"/g)).toHaveLength(2);
    expect(rows.indexOf('Security advisory')).toBeGreaterThan(rows.indexOf('Ask Corfedo'));
    expect(rows.indexOf('No matching advisories')).toBeGreaterThan(rows.indexOf('Security advisory'));
    const withRecent = markup([
      { kind: 'submit', text: 'x' },
      { kind: 'recent', entry: { id: '1', query: 'retry', submittedAt: new Date().toISOString() } },
    ]);
    expect(withRecent.indexOf('No matching advisories')).toBeLessThan(withRecent.indexOf('Recent'));
  });
});

describe('shortened repository filters', () => {
  const unit = '-repo:^github\\.com/acme/docs$';
  const editor = (doc: string, cursor = doc.length) => {
    let state = EditorState.create({ doc, selection: EditorSelection.cursor(cursor), extensions: [history(), repositoryUnits] });
    const run = (
      command: (target: { state: EditorState; dispatch: (transaction: ReturnType<EditorState['update']>) => void }) => boolean,
    ) =>
      command({
        state,
        dispatch: (transaction) => {
          state = transaction.state;
        },
      });
    return {
      run,
      get state() {
        return state;
      },
      move: (position: number) => {
        state = state.update({ selection: EditorSelection.cursor(position) }).state;
      },
    };
  };

  it('folds only terms whose whole value selects one repository exactly', () => {
    expect(foldableUnits(`retry ${unit} repo:^a$|^b$ repo:acme org:acme file:^src/`)).toEqual([
      { from: 6, to: 6 + unit.length, negated: true, repository: 'github.com/acme/docs', text: unit },
    ]);
    expect(foldableUnits('repo:^github\\.com/acme/a$')).toMatchObject([{ negated: false, repository: 'github.com/acme/a' }]);
  });
  it('selects the unit on the first Backspace, deletes it on the second and restores it on Undo', () => {
    const text = `retry ${unit}`;
    const view = editor(text);
    expect(view.run(selectUnitBefore)).toBe(true);
    expect(view.state.selection.main).toMatchObject({ from: 6, to: text.length });
    expect(view.run(selectUnitBefore)).toBe(false);
    // The second Backspace deletes the selection, as the default keymap does.
    view.run(({ state, dispatch }) => {
      dispatch(state.update(state.replaceSelection(''), { userEvent: 'delete.backward' }));
      return true;
    });
    expect(view.state.doc.toString()).toBe('retry ');
    view.run(undo);
    expect(view.state.doc.toString()).toBe(text);
  });
  it('expands a unit the cursor moves into and folds it again once the cursor leaves', () => {
    const text = `retry ${unit} x`;
    const view = editor(text, 6 + unit.length);
    expect(foldedUnits(view.state)).toHaveLength(1);
    expect(view.run(expandUnitBefore)).toBe(true);
    expect(view.state.selection.main.head).toBe(5 + unit.length);
    expect(foldedUnits(view.state)).toHaveLength(0);
    view.move(text.length);
    expect(foldedUnits(view.state)).toHaveLength(1);
    view.move(6);
    expect(view.run(expandUnitAfter)).toBe(true);
    expect(view.state.selection.main.head).toBe(7);
    expect(foldedUnits(view.state)).toHaveLength(0);
  });
});

describe('repository names', () => {
  const table = repositoryTable([
    {
      repositoryId: '7',
      repository: 'git.acme.dev/acme/pricing',
      host: 'git.acme.dev',
      provider: 'GitLab',
      owner: 'acme',
      name: 'pricing',
      archived: false,
      fork: false,
      public: true,
      dependencies: [],
    },
  ]);
  it('drops the forge host and qualifies names by owner only when several owners are shown', () => {
    expect(nameParts('git.acme.dev/acme/pricing', table)).toEqual({
      host: 'git.acme.dev',
      owner: 'acme',
      name: 'pricing',
      provider: 'GitLab',
    });
    expect(nameParts('gitlab.com/group/sub/api')).toEqual({ host: 'gitlab.com', owner: 'group/sub', name: 'api', provider: 'GitLab' });
    expect(severalOwners(['git.acme.dev/acme/pricing', 'github.com/acme/docs'], table)).toBe(false);
    expect(severalOwners(['git.acme.dev/acme/pricing', 'github.com/other/docs'], table)).toBe(true);
    expect(shortName('git.acme.dev/acme/pricing', false, table)).toBe('pricing');
    expect(shortName('git.acme.dev/acme/pricing', true, table)).toBe('acme/pricing');
  });
  it('shows the versions behind a depends_on: match, the first three of a long list, or the declared range', () => {
    const dependency = (installed: string[], declared: string[] = []) => ({
      value: 'nuget/npgsql',
      package: 'Npgsql',
      installed,
      declared,
    });
    expect(dependencyText(dependency(['8.0.3']))).toBe('Npgsql 8.0.3');
    expect(dependencyText(dependency(['8.0.3', '7.0.1']))).toBe('Npgsql 8.0.3, 7.0.1');
    expect(dependencyText(dependency(['9.0.0', '8.0.3', '7.0.1', '6.0.0', '5.0.0']))).toBe('Npgsql 9.0.0, 8.0.3, 7.0.1 +2');
    expect(dependencyText(dependency([], ['^8.0']))).toBe('Npgsql declared ^8.0');
    const row: SearchPage['repositoryTable'][number] = {
      repositoryId: '7',
      repository: 'github.com/acme/pricing',
      host: 'github.com',
      provider: 'GitHub',
      owner: 'acme',
      name: 'pricing',
      archived: false,
      fork: false,
      public: true,
      dependencies: [dependency(['8.0.3'])],
    };
    const actions = {
      repository: () => row,
      provider: () => 'GitHub',
      repositoryName: () => 'pricing',
      isOpen: () => false,
      open: () => {},
      narrow: () => {},
    };
    const markup = renderToStaticMarkup(
      <Results
        page={searchPage({
          resultType: 'Repository',
          repositoryTable: [row],
          results: [{ kind: 'Repository', repositoryId: '7', repository: row.repository }],
        })}
        actions={actions as unknown as ResultActions}
      />,
    );
    expect(markup.replace(/<[^>]+>/g, ' ').replace(/\s+/g, ' ')).toContain('pricing github.com/acme · Npgsql 8.0.3 Search in repository');
  });
});

describe('file results', () => {
  const chunk = (line: number, text: string) => ({
    bytes: { start: line * 100, end: line * 100 + text.length },
    lines: { start: line, end: line },
    content: text,
    highlights: [{ start: 0, end: text.length }],
  });
  // The engine returns chunks best first: the declaration at line 40, then a use at line 12, then line 90, then an import at line 1.
  const chunks = [chunk(40, 'class Policy'), chunk(12, 'Policy policy'), chunk(90, 'new Policy()'), chunk(1, 'using Policy;')];
  const file: FileResult = {
    kind: 'File',
    repositoryId: '7',
    repository: 'github.com/acme/pricing',
    path: 'src/Policy.cs',
    contentMatch: { ranges: [], rangesTruncated: false, chunksTruncated: false, chunks },
  };
  it('shows the best three chunks in line order, all chunks in line order once expanded, and opens the file at the best match', () => {
    expect(shownChunks(chunks, false).map((shown) => shown.lines.start)).toEqual([12, 40, 90]);
    expect(shownChunks(chunks, true).map((shown) => shown.lines.start)).toEqual([1, 12, 40, 90]);
    expect(fileTarget(file)).toEqual({ kind: 'source', repositoryId: '7', path: 'src/Policy.cs', lines: [40, 40] });
    const actions = { selected: new Set(), repositoryName: () => 'pricing', isOpen: () => false, open: () => {} };
    const text = renderToStaticMarkup(
      <TooltipProvider>
        <Results page={searchPage({ results: [file] })} actions={actions as unknown as ResultActions} />
      </TooltipProvider>,
    )
      .replace(/<[^>]+>/g, ' ')
      .replace(/\s+/g, ' ');
    expect(text).toContain('12 Policy policy ⋮ 27 lines 40 class Policy ⋮ 49 lines 90 new Policy() Show 1 more match in this file');
  });
});

describe('recent searches', () => {
  const entries: HistoryEntry[] = ['lease renewal repo:x', 'retry policy', 'claim LEASE lang:rust'].map((query, index) => ({
    id: `e${index}`,
    query,
    submittedAt: '2026-10-27T10:00:00Z',
  }));
  it('match every finished word of the draft and ignore the word being typed', () => {
    expect(matchingEntries(entries, 'lease re', 8).map((entry) => entry.id)).toEqual(['e0', 'e2']);
    expect(matchingEntries(entries, 'retry', 8)).toHaveLength(3);
    expect(matchingEntries(entries, '', 2)).toHaveLength(2);
  });
});

const session: BrowserSession = {
  actorId: 'actor-a',
  sessionId: 'session-a',
  connectionId: 'connection-a',
  securityContext: 'session-a:1:1',
  expiresAt: '2030-01-01T00:00:00Z',
  singleTenant: false,
  tenantId: 'tenant-a',
  workspaces: [],
  standing: 'Active',
  antiforgeryToken: 'csrf-test',
};
const tenant = { tenantId: 'tenant-a', name: 'A', origin: 'https://alpha.corfedo.test/' };
type Call = { method: string; path: string; query: URLSearchParams; csrf: string | null; body: unknown };

/** Answers browser client requests from `respond` and records them. */
function serve(respond: (call: Call) => { status?: number; body: unknown }) {
  const calls: Call[] = [];
  vi.stubGlobal('fetch', async (request: Request) => {
    const url = new URL(request.url);
    const text = await request.text();
    const call = {
      method: request.method,
      path: url.pathname,
      query: url.searchParams,
      csrf: request.headers.get('X-Corfedo-CSRF'),
      body: text ? JSON.parse(text) : undefined,
    };
    calls.push(call);
    const { status = 200, body } = respond(call);
    return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
  });
  return calls;
}

const page = (overrides: Partial<BrowserCodeSearchPage> = {}): BrowserCodeSearchPage => ({
  status: 'Complete',
  resultType: 'File',
  repositories: [],
  coverage: { total: 1, complete: 1, partial: 0, unavailable: 0 },
  scopeReduced: false,
  outputTruncated: false,
  unsearchedTexts: [],
  execution: { workUnits: '12', artifactsExamined: '2', partialReasons: [] },
  scope: {
    includedCount: 1,
    excludedCount: 0,
    contexts: [{ contextId: 'c1', name: 'Backend services', owner: 'Workspace' }],
    ignored: [],
    exclusions: [],
    exclusionTotals: [],
  },
  repositoryTable: [
    {
      repositoryId: '7',
      repository: 'github.com/acme/pricing',
      host: 'github.com',
      provider: 'GitHub',
      owner: 'acme',
      name: 'pricing',
      archived: false,
      fork: false,
      public: true,
      dependencies: [],
    },
  ],
  results: [
    {
      kind: 'File',
      repositoryId: '7',
      repository: 'github.com/acme/pricing',
      revision: 'a'.repeat(40),
      path: 'src/Policy.cs',
      language: 'csharp',
      contentMatch: {
        ranges: [{ start: '14', end: '20' }],
        rangesTruncated: true,
        chunksTruncated: false,
        chunks: [
          {
            bytes: { start: '10', end: '24' },
            lines: { start: '3', end: '3' },
            content: 'var żółw = 1;',
            highlights: [{ start: '4', end: '11' }],
          },
        ],
      },
    },
  ],
  ...overrides,
});

describe('search API', () => {
  beforeEach(() => {
    browserClient.setConfig({ baseUrl: 'http://corfedo.test' });
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });
  const scope = () => new SecurityScope(session, tenant, vi.fn());
  const search = (query: string, extra: Partial<SearchRequest> = {}) =>
    searchSource.search(scope(), { query, recordHistory: true, ...extra }, new AbortController().signal);

  it('runs searches with the antiforgery token, and maps the page', async () => {
    const calls = serve(() => ({ body: page({ unsearchedTexts: ['fn'] }) }));
    const response = await search('retry policy');
    expect(calls[0]).toMatchObject({
      method: 'POST',
      path: '/web-api/search/code',
      csrf: 'csrf-test',
      body: { query: 'retry policy', recordHistory: true },
    });
    if (!response.ok) throw new Error('expected a page');
    expect(response.page).toMatchObject({
      scope: {
        includedCount: 1,
        excludedCount: 0,
        contexts: [{ contextId: 'c1', name: 'Backend services', owner: 'Workspace' }],
        ignored: [],
        exclusions: [],
        exclusionTotals: [],
      },
      execution: { workUnits: 12, artifactsExamined: 2 },
      unsearchedTexts: ['fn'],
    });
    expect(response.page.elapsedMs).toBeGreaterThanOrEqual(0);
    const file = response.page.results[0] as FileResult;
    expect(file).toMatchObject({
      kind: 'File',
      language: 'csharp',
      contentMatch: { ranges: [{ start: 14, end: 20 }], rangesTruncated: true },
    });
    const chunk = file.contentMatch!.chunks[0];
    const [[from, to]] = utf16Ranges(chunk.content, chunk.highlights);
    expect(chunk.content.slice(from, to)).toBe('żółw');
    expect(matchLines(chunk)).toEqual([3, 3]);
  });
  it('maps a symbol page with its declaration totals and its continuation', async () => {
    serve(() => ({
      body: page({
        resultType: 'Symbol',
        continuation: 'symbols-2',
        results: [],
        declarationTotals: {
          declarations: '134',
          complete: false,
          repositories: [
            { repositoryId: '7', repository: 'github.com/acme/pricing', declarations: '100' },
            { repositoryId: '8', repository: 'github.com/acme/ledger', declarations: 34 },
          ],
          languages: [{ language: 'csharp', declarations: '134' }],
        },
      }),
    }));
    const response = await search('Policy type:symbol');
    if (!response.ok) throw new Error('expected a page');
    expect(response.page.continuation).toBe('symbols-2');
    expect(response.page.declarations).toEqual({
      declarations: 134,
      complete: false,
      repositories: [
        { repositoryId: '7', repository: 'github.com/acme/pricing', declarations: 100 },
        { repositoryId: '8', repository: 'github.com/acme/ledger', declarations: 34 },
      ],
      languages: [{ language: 'csharp', declarations: 134 }],
    });
    serve(() => ({ body: page() }));
    const files = await search('retry');
    expect(files.ok && files.page.declarations).toBeUndefined();
  });
  it('maps the repositories depends_on: and affected_by: could not decide and describes them by reason', async () => {
    serve(() => ({
      body: page({
        scope: {
          includedCount: 0,
          excludedCount: 0,
          contexts: [],
          ignored: [],
          exclusions: [
            {
              qualifier: 'depends_on',
              value: 'npm/react@^19',
              negated: false,
              reason: 'NotAnalysed',
              repositories: '1',
              repositoryIds: [],
            },
            {
              qualifier: 'affected_by',
              value: 'GHSA-aaaa-aaaa-aaaa',
              negated: true,
              reason: 'NotAnalysed',
              repositories: '2',
              repositoryIds: [],
            },
          ],
          exclusionTotals: [
            { qualifier: 'depends_on', reason: 'NotAnalysed', repositories: '1' },
            { qualifier: 'affected_by', reason: 'NotAnalysed', repositories: '2' },
          ],
        },
      }),
    }));
    const response = await search('depends_on:npm/react@^19 -affected_by:GHSA-aaaa-aaaa-aaaa retry');
    if (!response.ok) throw new Error('expected a page');
    const [dependency, advisory] = response.page.scope!.exclusions;
    expect(response.page.scope!.exclusionTotals).toEqual([
      { qualifier: 'depends_on', reason: 'NotAnalysed', repositories: 1 },
      { qualifier: 'affected_by', reason: 'NotAnalysed', repositories: 2 },
    ]);
    expect(dependency).toEqual({
      qualifier: 'depends_on',
      value: 'npm/react@^19',
      negated: false,
      reason: 'NotAnalysed',
      repositories: 1,
      repositoryIds: [],
    });
    expect(exclusionText(dependency)).toBe('1 repository excluded · not yet analyzed for dependencies');
    expect(exclusionText(advisory)).toBe('2 repositories excluded · not yet scanned for vulnerabilities');
  });
  it('completes depends_on: with ecosystems, then most used packages, then package names, then installed versions', async () => {
    const calls = serve((call) => ({
      body: {
        hasMore: false,
        suggestions: call.query.has('name')
          ? [
              {
                ecosystem: 'Npm',
                canonicalName: 'source-map-js',
                displayName: 'source-map-js',
                version: '1.2.1',
                insertion: 'npm/source-map-js@1.2.1',
              },
            ]
          : call.query.has('prefix')
            ? [{ ecosystem: 'Npm', canonicalName: 'source-map-js', displayName: 'source-map-js', insertion: 'npm/source-map-js' }]
            : [
                { ecosystem: 'Npm', canonicalName: 'react', displayName: 'react', insertion: 'npm/react', repositories: '12' },
                { ecosystem: 'Npm', canonicalName: 'zod', displayName: 'zod', insertion: 'npm/zod', repositories: 1 },
              ],
      },
    }));
    const values = (prefix: string) => searchSource.complete(scope(), 'depends_on', prefix, new AbortController().signal);
    expect(await values('np')).toEqual([
      { label: 'npm/', detail: 'npm', partial: true },
      { label: 'npm/source-map-js', detail: 'npm' },
    ]);
    expect(calls[0].query.get('prefix')).toBe('np');
    expect(await values('npm/')).toEqual([
      { label: 'npm/react', detail: '12 repositories' },
      { label: 'npm/zod', detail: '1 repository' },
    ]);
    expect(Object.fromEntries(calls[1].query)).toEqual({ purpose: 'SearchScope', ecosystem: 'Npm', limit: '20' });
    expect(await values('npm/source')).toEqual([{ label: 'npm/source-map-js', detail: 'npm' }]);
    expect(Object.fromEntries(calls[2].query)).toMatchObject({ purpose: 'SearchScope', ecosystem: 'Npm', prefix: 'source' });
    expect(await values('npm/source-map-js@1')).toEqual([{ label: 'npm/source-map-js@1.2.1' }]);
    expect(Object.fromEntries(calls[3].query)).toMatchObject({ ecosystem: 'Npm', name: 'source-map-js', versionPrefix: '1' });
    // After an operator, , or || the versions complete the last clause and keep the text before it.
    expect(await values('npm/source-map-js@>=1.0.0,<1')).toEqual([{ label: 'npm/source-map-js@>=1.0.0,<1.2.1' }]);
    expect(Object.fromEntries(calls[4].query)).toMatchObject({ name: 'source-map-js', versionPrefix: '1' });
    expect(await values('npm/source-map-js@<1||>= ')).toEqual([{ label: 'npm/source-map-js@<1||>= 1.2.1' }]);
    expect(Object.fromEntries(calls[5].query)).toMatchObject({ versionPrefix: '' });
    // A version typed without @ is offered after @ without a lookup.
    expect(await values('packagist/latte/latte>=3.1.7')).toEqual([
      { label: 'packagist/latte/latte@>=3.1.7', detail: 'Versions go after @', partial: true },
    ]);
    expect(await values('rubygems/rails~>7')).toEqual([{ label: 'rubygems/rails@~>7', detail: 'Versions go after @', partial: true }]);
    expect(calls).toHaveLength(6);
  });
  it('completes affected_by: with advisory IDs, those affecting searchable repositories first, and without a prefix', async () => {
    const calls = serve(() => ({
      body: {
        hasMore: false,
        notCurrent: [],
        suggestions: [
          { displayId: 'GHSA-bbbb-bbbb-bbbb', title: 'Prototype pollution', marker: 'No' },
          { displayId: 'GHSA-aaaa-aaaa-aaaa', matchedToken: 'CVE-2026-0001', title: 'ReDoS', marker: 'Yes' },
        ],
      },
    }));
    const values = (prefix: string) => searchSource.complete(scope(), 'affected_by', prefix, new AbortController().signal);
    expect(await values('CVE-2026')).toEqual([
      { label: 'GHSA-aaaa-aaaa-aaaa', detail: 'CVE-2026-0001 · ReDoS' },
      { label: 'GHSA-bbbb-bbbb-bbbb', detail: 'Prototype pollution' },
    ]);
    expect(calls[0]).toMatchObject({ path: '/web-api/security/advisory-completions' });
    expect(Object.fromEntries(calls[0].query)).toMatchObject({ purpose: 'SearchScope', prefix: 'CVE-2026' });
    expect(await values('')).toHaveLength(2);
    expect(Object.fromEntries(calls[1].query)).toEqual({ purpose: 'SearchScope', limit: '20' });
    expect(calls).toHaveLength(2);
  });
  it('tallies the query with the antiforgery token and maps the counts', async () => {
    const calls = serve(() => ({
      body: {
        files: '2175',
        complete: false,
        repositories: [
          { repositoryId: '7', repository: 'github.com/acme/pricing', files: '2000' },
          { repositoryId: '8', repository: 'github.com/acme/ledger', files: 175 },
        ],
        languages: [{ language: 'CSharp', files: '2175' }],
        notSearched: [{ repositoryId: '9', repository: 'github.com/acme/blog', failure: 'Deadline' }],
      },
    }));
    const tally = await searchSource.tally(scope(), 'retry repo:acme', new AbortController().signal);
    expect(calls[0]).toMatchObject({
      method: 'POST',
      path: '/web-api/search/tally',
      csrf: 'csrf-test',
      body: { query: 'retry repo:acme' },
    });
    expect(tally).toEqual({
      files: 2175,
      complete: false,
      repositories: [
        { repositoryId: '7', repository: 'github.com/acme/pricing', files: 2000 },
        { repositoryId: '8', repository: 'github.com/acme/ledger', files: 175 },
      ],
      languages: [{ language: 'CSharp', files: 2175 }],
      notSearched: [{ repositoryId: '9', repository: 'github.com/acme/blog', failure: 'Deadline' }],
    });
  });
  it('reports Gateway syntax messages and restarts continuations that no longer apply', async () => {
    let failure = { status: 400, body: { error: 'invalid_argument', message: 'Scope applies to the whole query.' } };
    serve(() => failure);
    expect(await search('(a or repo:x)')).toEqual({ ok: false, failure: { kind: 'syntax', message: 'Scope applies to the whole query.' } });
    expect(await search('a', { continuation: 'c' })).toEqual({ ok: false, failure: { kind: 'continuation' } });
    failure = { status: 410, body: { error: 'continuation_expired', message: 'Expired.' } };
    expect(await search('a', { continuation: 'c' })).toEqual({ ok: false, failure: { kind: 'continuation' } });
    failure = { status: 503, body: { error: 'unavailable', message: 'Try again.' } };
    await expect(search('a')).rejects.toBeInstanceOf(BrowserError);
  });
  it('decodes file reads and marks invalid UTF-8', async () => {
    let content = btoa(String.fromCharCode(...new TextEncoder().encode('zażółć\n')));
    const calls = serve(() => ({
      body: {
        status: 'Found',
        repository: 'github.com/acme/pricing',
        path: 'a.cs',
        revision: 'b'.repeat(40),
        language: 'csharp',
        content,
        lineCount: 1,
        fileSizeBytes: '11',
        truncated: false,
        lastLinePartial: false,
        contentOmitted: false,
      },
    }));
    const file = await searchSource.readFile(scope(), '1041', 'a.cs', undefined, new AbortController().signal);
    expect(calls[0]).toMatchObject({ method: 'GET', path: '/web-api/search/file' });
    expect(Object.fromEntries(calls[0].query)).toEqual({ repositoryId: '1041', path: 'a.cs' });
    expect(file).toMatchObject({
      text: 'zażółć\n',
      invalid: false,
      language: 'csharp',
      lineCount: 1,
      contentOmitted: false,
      sizeBytes: 11,
    });
    content = btoa('ok \xff\xfe');
    expect(await searchSource.readFile(scope(), 'r', 'b', 'c'.repeat(40), new AbortController().signal)).toMatchObject({
      text: 'ok ��',
      invalid: true,
    });
    expect(Object.fromEntries(calls[1].query)).toEqual({ repositoryId: 'r', path: 'b', revision: 'c'.repeat(40) });
  });
  it('maps history entries and completes values from scope names, owners and code completion', async () => {
    const calls = serve((call) =>
      call.path.endsWith('/history')
        ? {
            body: {
              keepSearchHistory: true,
              entries: [
                { entryId: 'e1', query: 'case:yes Foo', caseSensitive: true, resultType: 'File', lastSubmittedAt: '2026-10-14T10:00:00Z' },
                { entryId: 'e2', query: 'how', caseSensitive: false, resultType: 'File', lastSubmittedAt: '2026-10-14T09:00:00Z' },
              ],
            },
          }
        : call.path.endsWith('/scope-names')
          ? {
              body: {
                matches:
                  call.query.get('target') === 'Contexts'
                    ? [
                        { kind: 'Context', name: 'Backend', contextId: 'c1', owner: 'Personal' },
                        { kind: 'Context', name: 'Billing', contextId: 'c2', owner: 'Workspace' },
                      ]
                    : call.query.get('target') === 'Owners'
                      ? [
                          { kind: 'Owner', name: 'acme', repositoryCount: 1200 },
                          { kind: 'Owner', name: 'acme/platform', repositoryCount: 1 },
                        ]
                      : [{ kind: 'Repository', name: 'github.com/acme/pricing' }],
              },
            }
          : call.path.endsWith('/history/e1/remove')
            ? { body: { removed: 1 } }
            : { body: { status: 'Complete', suggestions: ['src/Policy.cs'], hasMore: false } },
    );
    const history = await searchSource.history(scope(), new AbortController().signal);
    expect(history.map((entry) => [entry.id, entry.query])).toEqual([
      ['e1', 'case:yes Foo'],
      ['e2', 'how'],
    ]);
    await searchSource.removeHistory(scope(), 'e1');
    expect(calls.at(-1)).toMatchObject({ method: 'POST', path: '/web-api/search/history/e1/remove', csrf: 'csrf-test' });
    expect(await searchSource.complete(scope(), 'repo', '^github\\.com/ac', new AbortController().signal)).toEqual([
      { label: 'github.com/acme/pricing' },
    ]);
    expect(Object.fromEntries(calls.at(-1)!.query)).toMatchObject({ prefix: 'github.com/ac', target: 'Repositories' });
    expect(await searchSource.complete(scope(), 'context', 'B', new AbortController().signal)).toEqual([
      { label: 'Backend', detail: 'Yours' },
      { label: 'Billing', detail: 'Workspace' },
    ]);
    expect(await searchSource.complete(scope(), 'file', '^src/Po', new AbortController().signal)).toEqual([{ label: 'src/Policy.cs' }]);
    expect(Object.fromEntries(calls.at(-1)!.query)).toMatchObject({ field: 'Path', prefix: 'src/Po' });
    expect(await searchSource.complete(scope(), 'org', 'ac', new AbortController().signal)).toEqual([
      { label: 'acme', detail: '1,200 repositories' },
      { label: 'acme/platform', detail: '1 repository' },
    ]);
    expect(Object.fromEntries(calls.at(-1)!.query)).toMatchObject({ prefix: 'ac', target: 'Owners' });
  });
  it('puts a recorded first page at the top of the cached history', async () => {
    serve(() => ({ body: page() }));
    const current = scope();
    current.queries.setQueryData(searchKeys.history(current), [
      { id: 'e1', query: 'retry', submittedAt: '2026-10-14T09:00:00Z' },
      { id: 'e2', query: 'other', submittedAt: '2026-10-14T08:00:00Z' },
    ]);
    await current.queries.fetchQuery(searchQuery(current, { query: 'retry', recordHistory: true }));
    const entries = current.queries.getQueryData<HistoryEntry[]>(searchKeys.history(current))!;
    expect(entries.map((entry) => entry.query)).toEqual(['retry', 'other']);
    expect(entries[0].id).toMatch(/^pending:/);
  });
});

const searchPage = (overrides: Partial<SearchPage> = {}): SearchPage => ({
  status: 'Complete',
  resultType: 'File',
  results: [],
  repositoryTable: [],
  repositories: [],
  coverage: { total: 3, complete: 3, partial: 0, unavailable: 0 },
  outputTruncated: false,
  unsearchedTexts: [],
  elapsedMs: 1,
  ...overrides,
});

const tally = (overrides: Partial<Tally> = {}): Tally => ({
  files: 0,
  repositories: [],
  languages: [],
  complete: true,
  notSearched: [],
  ...overrides,
});

const declarations = (overrides: Partial<DeclarationTotals> = {}): DeclarationTotals => ({
  declarations: 0,
  repositories: [],
  languages: [],
  complete: true,
  ...overrides,
});

describe('toolbar', () => {
  it('says how the results are ordered by result type', () => {
    expect(ordering(searchPage())).toBe('Files that use your words in their code, symbol names and paths come first.');
    expect(ordering(searchPage({ resultType: 'Symbol' }))).toBe('Symbols whose names match the words, in any order and naming style.');
    expect(ordering(searchPage({ resultType: 'Path' }))).toBe('Files whose paths match the query.');
    expect(ordering(searchPage({ resultType: 'Repository' }))).toBe('Repositories that match the query.');
  });
  it('marks operators in query text as the grammar reads them', () => {
    const html = renderToStaticMarkup(<Highlighted text="file:a or file:b OR x or y" />);
    expect(html).toContain('<span class="font-semibold text-[color:var(--syntax-function)]">OR</span>');
    expect(html.match(/>or<\/span>/g)).toHaveLength(1);
  });
  it('counts files and repositories from the tally, a trailing + while it is incomplete, and the results without one', () => {
    const repositories = ['a', 'b'].map((name) => ({ repositoryId: name, repository: name, files: 1 }));
    expect(countLine(searchPage(), tally({ files: 2175, repositories }))).toBe('2,175 files in 2 repositories');
    expect(countLine(searchPage(), tally({ files: 2175, repositories, complete: false }))).toBe('2,175+ files in 2+ repositories');
    expect(countLine(searchPage(), tally({ files: 1, repositories: repositories.slice(0, 1) }))).toBe('1 file in 1 repository');
    expect(countLine(searchPage({ resultType: 'Repository' }), tally({ files: 5, repositories }))).toBe('2 repositories');
    const file = (repositoryId: string) => ({ kind: 'File' as const, repositoryId, repository: repositoryId, path: 'a.rs' });
    expect(countLine(searchPage({ results: [file('a'), file('b'), file('b')], continuation: 'next' }))).toBe('3+ files in 2+ repositories');
    const symbol = (repositoryId: string) => ({ kind: 'Symbol' as const, repositoryId, repository: repositoryId, path: 'a.rs' });
    expect(countLine(searchPage({ resultType: 'Symbol', results: [symbol('a'), symbol('b'), symbol('b')] }))).toBe(
      '3 symbols in 2 repositories',
    );
    expect(countLine(searchPage({ resultType: 'Repository', results: [{ kind: 'Repository', repositoryId: 'a', repository: 'a' }] }))).toBe(
      '1 repository',
    );
    expect(countLine(searchPage(), tally())).toBe('0 files in 0 repositories');
  });
  it('counts symbols from the page totals, a trailing + while they are incomplete, on every page', () => {
    const repositories = Array.from({ length: 22 }, (_, index) => ({ repositoryId: `${index}`, repository: `r${index}`, declarations: 6 }));
    const symbol = (repositoryId: string) => ({ kind: 'Symbol' as const, repositoryId, repository: repositoryId, path: 'a.rs' });
    const symbols = (totals: DeclarationTotals) =>
      searchPage({ resultType: 'Symbol', results: [symbol('a')], continuation: 'next', declarations: totals });
    expect(countLine(symbols(declarations({ declarations: 134, repositories })))).toBe('134 symbols in 22 repositories');
    expect(countLine(symbols(declarations({ declarations: 134, repositories, complete: false })))).toBe('134+ symbols in 22+ repositories');
    expect(countLine(symbols(declarations({ declarations: 134, repositories })), undefined, false)).toBe('134 symbols in 22 repositories');
    expect(countLine(symbols(declarations({ declarations: 1, repositories: repositories.slice(0, 1) })))).toBe('1 symbol in 1 repository');
  });
  it('counts a later page of results without counts as a lower bound', () => {
    const file = (repositoryId: string) => ({ kind: 'File' as const, repositoryId, repository: repositoryId, path: 'a.rs' });
    expect(countLine(searchPage({ results: [file('a'), file('b')] }), undefined, false)).toBe('2+ files in 2+ repositories');
    expect(countLine(searchPage({ results: [file('a'), file('b')] }))).toBe('2 files in 2 repositories');
    expect(
      countLine(
        searchPage({ resultType: 'Repository', results: [{ kind: 'Repository', repositoryId: 'a', repository: 'a' }] }),
        undefined,
        false,
      ),
    ).toBe('1+ repositories');
  });
  it('orders facet rows by count, highest first, then by name', () => {
    const row = (value: string, count?: number) => ({ value, count });
    expect(byCount([row('rust', 226), row('csharp', 1248), row('sql', 3), row('css', 3)]).map((x) => x.value)).toEqual([
      'csharp',
      'rust',
      'css',
      'sql',
    ]);
    expect(byCount([row('b'), row('a')]).map((x) => x.value)).toEqual(['b', 'a']);
  });
  it('shows the tally counts in the facets, lower bounds with a trailing +, and the result rows without counts without a tally', () => {
    const table = repositoryTable([]);
    const selection = { repositories: new Set<string>(), excluded: new Set<string>(), owners: new Set<string>() };
    const actions = { repository: () => {}, exclude: () => {}, owner: () => {}, language: () => {} };
    const text = (markup: string) => markup.replace(/<[^>]+>/g, ' ').replace(/\s+/g, ' ');
    const counted = text(
      renderToStaticMarkup(
        <Facets
          page={searchPage()}
          table={table}
          selection={selection}
          actions={actions}
          tally={tally({
            files: 40,
            complete: false,
            repositories: [{ repositoryId: '7', repository: 'github.com/acme/pricing', files: 40 }],
            languages: [{ language: 'CSharp', files: 40 }],
          })}
        />,
      ),
    );
    expect(counted).toContain('pricing 40+');
    expect(counted).toContain('C# 40+');
    const file = { kind: 'File' as const, repositoryId: '7', repository: 'github.com/acme/pricing', path: 'a.cs', language: 'csharp' };
    const uncounted = text(
      renderToStaticMarkup(<Facets page={searchPage({ results: [file] })} table={table} selection={selection} actions={actions} />),
    );
    expect(uncounted).toContain('pricing');
    expect(uncounted).not.toMatch(/\d/);
  });
  it('lists the selected owners, those no result has without a count, so they can be cleared', () => {
    const selection = { repositories: new Set<string>(), excluded: new Set<string>(), owners: new Set(['acme', 'globex']) };
    const actions = { repository: () => {}, exclude: () => {}, owner: () => {}, language: () => {} };
    const file = { kind: 'File' as const, repositoryId: '7', repository: 'github.com/Acme/pricing', path: 'a.cs', language: 'csharp' };
    const markup = renderToStaticMarkup(
      <Facets page={searchPage({ results: [file] })} table={repositoryTable([])} selection={selection} actions={actions} />,
    );
    const owners = markup.slice(markup.indexOf('>Owners<'), markup.indexOf('>Languages<'));
    const rows = [...owners.matchAll(/aria-pressed="(\w+)"[^>]*>(.*?)<\/button>/g)].map(([, pressed, row]) => [
      row.replace(/<[^>]+>/g, ''),
      pressed,
    ]);
    expect(rows).toEqual([
      ['Acme', 'true'],
      ['globex', 'true'],
    ]);
  });
  it("shows a symbol page's declaration totals in the facets, lower bounds with a trailing +", () => {
    const table = repositoryTable([]);
    const selection = { repositories: new Set<string>(), excluded: new Set<string>(), owners: new Set<string>() };
    const actions = { repository: () => {}, exclude: () => {}, owner: () => {}, language: () => {} };
    const text = (markup: string) => markup.replace(/<[^>]+>/g, ' ').replace(/\s+/g, ' ');
    const symbol = { kind: 'Symbol' as const, repositoryId: '7', repository: 'github.com/acme/pricing', path: 'a.cs', language: 'csharp' };
    const page = (complete: boolean) =>
      searchPage({
        resultType: 'Symbol',
        results: [symbol],
        declarations: declarations({
          declarations: 12,
          complete,
          repositories: [
            { repositoryId: '7', repository: 'github.com/acme/pricing', declarations: 9 },
            { repositoryId: '8', repository: 'github.com/acme/ledger', declarations: 3 },
          ],
          languages: [
            { language: 'csharp', declarations: 10 },
            { language: 'rust', declarations: 2 },
          ],
        }),
      });
    const exact = text(renderToStaticMarkup(<Facets page={page(true)} table={table} selection={selection} actions={actions} />));
    expect(exact).toContain('pricing 9');
    expect(exact).toContain('ledger 3');
    expect(exact).toContain('C# 10');
    expect(exact).toContain('Rust 2');
    expect(text(renderToStaticMarkup(<Facets page={page(false)} table={table} selection={selection} actions={actions} />))).toContain(
      'pricing 9+',
    );
  });
});

describe('dependency entries', () => {
  it('open the package without its version constraint, or the advisory', () => {
    const text = 'retry depends_on:npm/@types/node@>=20 -affected_by:GHSA-aaaa-bbbb-cccc depends_on:nope/x (a or b)';
    const entries = dependencyEntries(text, readQuery(text));
    expect(entries).toEqual([
      { text: 'depends_on:npm/@types/node@>=20', package: { ecosystem: 'Npm', name: '@types/node' } },
      { text: '-affected_by:GHSA-aaaa-bbbb-cccc', advisory: 'GHSA-aaaa-bbbb-cccc' },
    ]);
  });
});

describe('coverage', () => {
  const notIndexed = (repositoryId: string) => ({
    repositoryId,
    repository: `github.com/acme/${repositoryId}`,
    state: 'Unavailable' as const,
    failure: 'NotIndexed' as const,
    partialReasons: [],
  });
  const page = searchPage({
    repositories: [notIndexed('blog'), notIndexed('wiki')],
    repositoryTable: [
      {
        repositoryId: '9',
        repository: 'github.com/acme/legacy',
        host: 'github.com',
        provider: 'GitHub',
        owner: 'acme',
        name: 'legacy',
        archived: false,
        fork: false,
        public: true,
        dependencies: [],
      },
    ],
    scope: {
      includedCount: 2,
      excludedCount: 0,
      contexts: [],
      ignored: [],
      exclusions: [
        { qualifier: 'depends_on', value: 'npm/react', negated: false, reason: 'NotAnalysed', repositories: 1, repositoryIds: ['9'] },
      ],
      exclusionTotals: [{ qualifier: 'depends_on', reason: 'NotAnalysed', repositories: 1 }],
    },
  });
  it('lists the repositories the resolved scope could not search or decide, the one for a filter in the query first', () => {
    expect(coverageItems(page, readQuery('retry'))).toEqual([
      { kind: 'notIndexed', count: 2, names: ['github.com/acme/blog', 'github.com/acme/wiki'], repositoryIds: ['blog', 'wiki'] },
      {
        kind: 'depends_on',
        reason: 'NotAnalysed',
        count: 1,
        names: ['github.com/acme/legacy'],
        repositoryIds: ['9'],
        values: ['npm/react'],
      },
    ]);
    const [first, second] = coverageItems(page, readQuery('retry depends_on:npm/react'));
    expect([coverageLabel(first), coverageLabel(second)]).toEqual(['1 not analyzed', '2 not indexed']);
    expect(coverageItems(searchPage(), readQuery('retry'))).toEqual([]);
  });
  it('adds the repositories the tally could not count, without those the page reports already', () => {
    const counted = tally({
      complete: false,
      notSearched: [
        { repositoryId: 'blog', repository: 'github.com/acme/blog', failure: 'NotIndexed' },
        { repositoryId: 'docs', repository: 'github.com/acme/docs', failure: 'NotIndexed' },
        { repositoryId: 'api', repository: 'github.com/acme/api', failure: 'Deadline' },
      ],
    });
    const items = coverageItems(page, readQuery('retry'), counted);
    expect(items).toMatchObject([
      { kind: 'notIndexed', count: 3, repositoryIds: ['blog', 'wiki', 'docs'] },
      { kind: 'depends_on' },
      { kind: 'notCounted', count: 1, names: ['github.com/acme/api'], repositoryIds: ['api'] },
    ]);
    expect(coverageLabel(items[2])).toBe('1 not counted');
    expect(coverageReason(items[2])).toBe('This repository could not be counted, so the real counts may be higher.');
  });
  it('counts a repository that several filters of a union left out once', () => {
    const exclusion = (value: string) => ({
      qualifier: 'depends_on',
      value,
      negated: false,
      reason: 'NotAnalysed' as const,
      repositories: 1,
      repositoryIds: ['9'],
    });
    const union = searchPage({
      repositoryTable: page.repositoryTable,
      scope: {
        includedCount: 2,
        excludedCount: 0,
        contexts: [],
        ignored: [],
        exclusions: [exclusion('npm/axios'), exclusion('npm/got')],
        exclusionTotals: [{ qualifier: 'depends_on', reason: 'NotAnalysed', repositories: 1 }],
      },
    });
    expect(coverageItems(union, readQuery('retry (depends_on:npm/axios or depends_on:npm/got)'))).toEqual([
      {
        kind: 'depends_on',
        reason: 'NotAnalysed',
        count: 1,
        names: ['github.com/acme/legacy'],
        repositoryIds: ['9'],
        values: ['npm/axios', 'npm/got'],
      },
    ]);
  });
  it('gives each reason a filter left repositories out for its own item, uncertain ones first', () => {
    const exclusion = (value: string, reason: ScopeExclusion['reason'], repositoryIds: string[]) => ({
      qualifier: 'affected_by',
      value,
      negated: false,
      reason,
      repositories: repositoryIds.length,
      repositoryIds,
    });
    const union = searchPage({
      repositoryTable: page.repositoryTable,
      scope: {
        includedCount: 0,
        excludedCount: 0,
        contexts: [],
        ignored: [],
        exclusions: [
          exclusion('CVE-2025-30066', 'NotAnalysed', ['8']),
          exclusion('CVE-2025-30066', 'Uncertain', ['9']),
          exclusion('GHSA-aaaa-bbbb-cccc', 'NotAnalysed', ['8']),
        ],
        exclusionTotals: [
          { qualifier: 'affected_by', reason: 'Uncertain', repositories: 1 },
          { qualifier: 'affected_by', reason: 'NotAnalysed', repositories: 1 },
        ],
      },
    });
    const items = coverageItems(union, readQuery('(affected_by:CVE-2025-30066 or affected_by:GHSA-aaaa-bbbb-cccc)'));
    expect(items.map(coverageLabel)).toEqual(['1 uncertain', '1 not scanned']);
    expect(items).toMatchObject([
      { reason: 'Uncertain', names: ['github.com/acme/legacy'], values: ['CVE-2025-30066'] },
      { reason: 'NotAnalysed', repositoryIds: ['8'], values: ['CVE-2025-30066', 'GHSA-aaaa-bbbb-cccc'] },
    ]);
  });
  it('gives the reason in one sentence', () => {
    const item = (kind: 'depends_on' | 'affected_by', reason: ScopeExclusion['reason'], count: number) => ({
      kind,
      reason,
      count,
      names: [],
      repositoryIds: [],
      values: [],
    });
    expect(coverageReason(item('depends_on', 'NotAnalysed', 1))).toBe(
      "Its dependencies are not analyzed yet, so this search can't tell whether it uses the package. It is left out.",
    );
    expect(coverageReason(item('affected_by', 'NotAnalysed', 2))).toBe(
      "They are not scanned for vulnerabilities yet, so this search can't tell whether the advisory affects them. They are left out.",
    );
    expect(coverageReason(item('affected_by', 'Uncertain', 2))).toBe(
      "The versions they use can't be matched to the advisory, so this search can't tell whether the advisory affects them. They are left out.",
    );
    expect(coverageReason(item('depends_on', 'Uncertain', 1))).toBe(
      "The version it uses can't be checked against the constraint, so this search can't tell whether it matches. It is left out.",
    );
    expect(coverageReason(item('affected_by', 'NoAccess', 1))).toBe(
      "You can't see its security findings, so this search can't tell whether the advisory affects it. It is left out.",
    );
    expect([
      coverageLabel(item('depends_on', 'Uncertain', 3)),
      coverageLabel(item('depends_on', 'NoAccess', 1)),
      coverageLabel(item('affected_by', 'NoAccess', 2)),
    ]).toEqual(['3 version not checked', '1 no dependency access', '2 no security access']);
    expect(coverageReason({ kind: 'notIndexed', count: 4, names: [], repositoryIds: [] })).toBe(
      'These repositories are not indexed yet, so they are not searched.',
    );
  });
});

describe('notices', () => {
  const coverage = (repository: string, failure: SearchPage['repositories'][number]['failure']) =>
    ({
      repositoryId: repository,
      repository: `github.com/acme/${repository}`,
      state: 'Unavailable',
      failure,
      partialReasons: [],
    }) as SearchPage['repositories'][number];
  const retry = () => {};
  it('leaves repositories not indexed to the coverage item and names failed ones with Try again', () => {
    expect(pageNotice(searchPage({ repositories: [coverage('new', 'NotIndexed')] }), false, retry)).toBeUndefined();
    expect(
      pageNotice(searchPage({ repositories: [coverage('new', 'NotIndexed'), coverage('old', 'EngineFailure')] }), false, retry),
    ).toEqual({
      tone: 'warning',
      text: '1 repository could not be searched: old. Results may be incomplete.',
      action: { label: 'Try again', run: retry },
    });
  });
  it('leaves a search where no repository could be searched to the empty results', () => {
    const failed = [coverage('old', 'EngineFailure'), coverage('new', 'NotIndexed')];
    const page = searchPage({ repositories: failed, coverage: { total: 2, complete: 0, partial: 0, unavailable: 2 } });
    expect(nothingSearched(page)).toBe(true);
    expect(pageNotice(page, false, retry)).toBeUndefined();
    expect(nothingSearched(searchPage({ repositories: failed, coverage: { total: 3, complete: 1, partial: 0, unavailable: 2 } }))).toBe(
      false,
    );
    // A search stopped at its time limit before its first result searched nothing, and the empty results say so.
    expect(
      pageNotice(
        searchPage({
          repositories: [coverage('old', 'Deadline')],
          coverage: { total: 1, complete: 0, partial: 0, unavailable: 1 },
          execution: { workUnits: 0, artifactsExamined: 0, partialReasons: ['Deadline'] },
        }),
        false,
        retry,
      ),
    ).toBeUndefined();
  });
  it('puts a restarted page before every other callout', () => {
    expect(pageNotice(searchPage({ repositories: [coverage('old', 'EngineFailure')] }), true, retry)).toEqual({
      tone: 'info',
      text: 'Results changed since that page was loaded, so they start from the first page.',
    });
    expect(
      pageNotice(searchPage({ execution: { workUnits: 1, artifactsExamined: 1, partialReasons: ['Deadline'] } }), false, retry),
    ).toMatchObject({ tone: 'warning', action: { label: 'Retry' } });
  });
  it('names the texts that were not searched after every other callout', () => {
    expect(pageNotice(searchPage({ unsearchedTexts: ['fn'] }), false, retry)).toEqual({
      tone: 'info',
      text: '"fn" was not searched because it has only short or common words. Put it in quotes to match it exactly.',
    });
    expect(pageNotice(searchPage({ unsearchedTexts: ['fn', 'it'] }), false, retry)).toEqual({
      tone: 'info',
      text: '"fn" and "it" were not searched because they have only short or common words. Put them in quotes to match them exactly.',
    });
    expect(pageNotice(searchPage({ unsearchedTexts: ['fn'], outputTruncated: true }), false, retry)?.text).toMatch(
      /^Showing the first part/,
    );
  });
  it('names repository, context and owner filters that match nothing as written, excluded ones with their minus', () => {
    const scope = (ignored: NonNullable<SearchPage['scope']>['ignored']) =>
      searchPage({ scope: { includedCount: 1, excludedCount: 0, contexts: [], ignored, exclusions: [], exclusionTotals: [] } });
    expect(pageNotice(scope([{ kind: 'Organization', value: 'acmee', excluded: false }]), false, retry)).toEqual({
      tone: 'warning',
      text: 'org:acmee matches no repository you can access.',
    });
    expect(pageNotice(scope([{ kind: 'Context', value: 'Backend', excluded: true }]), false, retry)).toEqual({
      tone: 'warning',
      text: '-context:Backend matches no repository you can access, so it leaves nothing out.',
    });
    expect(
      pageNotice(
        scope([
          { kind: 'Repository', value: 'docz', excluded: true },
          { kind: 'Context', value: 'Backend', excluded: false },
          { kind: 'Organization', value: 'globx', excluded: true },
        ]),
        false,
        retry,
      ),
    ).toEqual({
      tone: 'warning',
      text: 'context:Backend matches no repository you can access. -repo:docz and -org:globx match no repository you can access, so they leave nothing out.',
    });
  });
});
