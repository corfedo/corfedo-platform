import {
  browserClearSearchHistory,
  browserCompleteCode,
  browserPackageCompletions,
  browserReadFile,
  browserRemoveSearchHistory,
  browserScopeNames,
  browserSearchCode,
  browserSearchHistory,
  browserSecurityAdvisoryCompletions,
  browserTallyCode,
  type BrowserCodeSearchPage,
  type BrowserCodeSearchResult,
  type BrowserSearchDiagnostics,
} from '../../../api/generated';
import { BrowserError, responseData } from '../../../api/http';
import type { SecurityScope } from '../../../app/security';
import type {
  Completion,
  SearchDiagnostics,
  HistoryEntry,
  SearchPage,
  SearchRequest,
  SearchResponse,
  SearchResult,
  SourceFile,
  Tally,
} from '../model';
import { canonicalField } from '../query/syntax';
import { ownerLabels } from '../../contexts/model';
import { ecosystemNames, ecosystemOf, ecosystems, ecosystemToken } from '../../security/model';

/*
 * The search operations the page uses, each one Web API route under /web-api/search.
 * Scope and filters travel in the query text.
 */

const number = (value: number | string) => Number(value);
const range = (value: { start: number | string; end: number | string }) => ({ start: number(value.start), end: number(value.end) });

function result(value: BrowserCodeSearchResult): SearchResult {
  const base = { repositoryId: value.repositoryId, repository: value.repository };
  if (value.kind === 'Repository') return { kind: 'Repository', ...base };
  if (value.kind === 'Symbol')
    return {
      kind: 'Symbol',
      ...base,
      revision: value.revision ?? undefined,
      path: value.path ?? '',
      status: value.status ?? undefined,
      snippet: value.snippet ?? undefined,
      language: value.language || undefined,
      symbol: value.symbol ? { name: value.symbol.name, kind: value.symbol.kind, lines: range(value.symbol.lines) } : undefined,
    };
  const content = value.contentMatch;
  return {
    kind: 'File',
    ...base,
    revision: value.revision ?? undefined,
    path: value.path ?? '',
    language: value.language || undefined,
    contentMatch: content
      ? {
          ranges: content.ranges.map(range),
          rangesTruncated: content.rangesTruncated,
          chunksTruncated: content.chunksTruncated,
          chunks: content.chunks.map((chunk) => ({
            bytes: range(chunk.bytes),
            lines: range(chunk.lines),
            content: chunk.content,
            highlights: chunk.highlights.map(range),
          })),
        }
      : undefined,
  };
}

const optional = (value: number | string | null | undefined) => (value == null ? undefined : number(value));
const diagnostics = (value: BrowserSearchDiagnostics): SearchDiagnostics => ({
  phases: {
    prepareUs: number(value.phases.prepareUs),
    executeUs: number(value.phases.executeUs),
    completeUs: number(value.phases.completeUs),
    totalUs: number(value.phases.totalUs),
  },
  groups: value.groups.map((group) => ({
    index: number(group.index),
    repositories: number(group.repositories),
    attempts: group.attempts.map((attempt) => ({
      nodeId: attempt.nodeId ?? undefined,
      outcome: attempt.outcome,
      leaseUs: number(attempt.leaseUs),
      gatewayQueueUs: number(attempt.gatewayQueueUs),
      callUs: number(attempt.callUs),
      engineQueueUs: optional(attempt.engineQueueUs),
      engineComputeUs: optional(attempt.engineComputeUs),
    })),
  })),
});

function page(value: BrowserCodeSearchPage, elapsedMs: number): SearchPage {
  return {
    status: value.status,
    resultType: value.resultType,
    results: value.results.map(result),
    execution: value.execution
      ? {
          workUnits: number(value.execution.workUnits),
          artifactsExamined: number(value.execution.artifactsExamined),
          partialReasons: value.execution.partialReasons,
        }
      : undefined,
    repositoryTable: value.repositoryTable,
    repositories: value.repositories,
    coverage: {
      total: number(value.coverage.total),
      complete: number(value.coverage.complete),
      partial: number(value.coverage.partial),
      unavailable: number(value.coverage.unavailable),
    },
    scope: value.scope
      ? {
          includedCount: number(value.scope.includedCount),
          excludedCount: number(value.scope.excludedCount),
          contexts: value.scope.contexts.map((item) => ({ contextId: item.contextId, name: item.name, owner: item.owner })),
          ignored: value.scope.ignored.map((item) => ({ kind: item.kind, value: item.value ?? undefined, excluded: item.excluded })),
          exclusions: value.scope.exclusions.map((item) => ({ ...item, repositories: number(item.repositories) })),
          exclusionTotals: value.scope.exclusionTotals.map((item) => ({
            qualifier: item.qualifier,
            reason: item.reason,
            repositories: number(item.repositories),
          })),
        }
      : undefined,
    outputTruncated: value.outputTruncated,
    unsearchedTexts: value.unsearchedTexts,
    continuation: value.continuation ?? undefined,
    declarations: value.declarationTotals
      ? {
          declarations: number(value.declarationTotals.declarations),
          complete: value.declarationTotals.complete,
          repositories: value.declarationTotals.repositories.map((item) => ({
            repositoryId: item.repositoryId,
            repository: item.repository,
            declarations: number(item.declarations),
          })),
          languages: value.declarationTotals.languages.map((item) => ({
            language: item.language,
            declarations: number(item.declarations),
          })),
        }
      : undefined,
    elapsedMs: Math.round(elapsedMs),
    diagnostics: value.diagnostics ? diagnostics(value.diagnostics) : undefined,
  };
}

/** File bytes as text: invalid UTF-8 becomes replacement characters and marks the file. */
export function decodeContent(base64: string) {
  const bytes = Uint8Array.from(atob(base64), (char) => char.charCodeAt(0));
  try {
    return { text: new TextDecoder('utf-8', { fatal: true }).decode(bytes), invalid: false };
  } catch {
    return { text: new TextDecoder('utf-8').decode(bytes), invalid: true };
  }
}

/**
 * One page of a search. A later page whose continuation no longer applies (expired, or the query, scope or snapshot changed) is a
 * continuation failure; any other invalid argument is the Gateway's syntax message.
 */
async function search(scope: SecurityScope, request: SearchRequest, signal: AbortSignal): Promise<SearchResponse> {
  const common = { client: scope.client, signal, headers: scope.headers };
  const body = {
    query: request.query,
    continuation: request.continuation,
    recordHistory: request.recordHistory,
    includeDiagnostics: request.diagnostics,
  };
  const started = performance.now();
  try {
    const value = await responseData(browserSearchCode({ ...common, body }));
    return { ok: true, page: page(value, performance.now() - started) };
  } catch (error) {
    if (!(error instanceof BrowserError)) throw error;
    if (request.continuation && (error.code === 'continuation_expired' || error.code === 'invalid_argument'))
      return { ok: false, failure: { kind: 'continuation' } };
    if (error.code === 'invalid_argument') return { ok: false, failure: { kind: 'syntax', message: error.message } };
    throw error;
  }
}

/** The tally of a search's text: the files it matches on all pages, in total, per repository and per language. */
async function tally(scope: SecurityScope, query: string, signal: AbortSignal): Promise<Tally> {
  const value = await responseData(browserTallyCode({ client: scope.client, signal, headers: scope.headers, body: { query } }));
  return {
    files: number(value.files),
    complete: value.complete,
    repositories: value.repositories.map((item) => ({
      repositoryId: item.repositoryId,
      repository: item.repository,
      files: number(item.files),
    })),
    languages: value.languages.map((item) => ({ language: item.language, files: number(item.files) })),
    notSearched: value.notSearched.map((item) => ({ repositoryId: item.repositoryId, repository: item.repository, failure: item.failure })),
  };
}

async function readFile(
  scope: SecurityScope,
  repositoryId: string,
  path: string,
  revision: string | undefined,
  signal: AbortSignal,
): Promise<SourceFile> {
  const value = await responseData(browserReadFile({ client: scope.client, signal, query: { repositoryId, path, revision } }));
  return {
    status: value.status,
    repository: value.repository,
    path: value.path,
    revision: value.revision ?? undefined,
    language: value.language ?? undefined,
    ...decodeContent(value.content),
    lineCount: number(value.lineCount),
    truncated: value.truncated,
    contentOmitted: value.contentOmitted,
    sizeBytes: number(value.fileSizeBytes),
  };
}

/** Recent searches, newest first. */
async function history(scope: SecurityScope, signal: AbortSignal): Promise<HistoryEntry[]> {
  const value = await responseData(browserSearchHistory({ client: scope.client, signal }));
  return value.entries.map((entry) => ({ id: entry.entryId, query: entry.query, submittedAt: entry.lastSubmittedAt }));
}

const removeHistory = (scope: SecurityScope, id: string) =>
  scope.run((signal) =>
    responseData(browserRemoveSearchHistory({ client: scope.client, signal, headers: scope.headers, path: { entryId: id } })),
  );
const clearHistory = (scope: SecurityScope) =>
  scope.run((signal) => responseData(browserClearSearchHistory({ client: scope.client, signal, headers: scope.headers })));

/**
 * Values for the field at the cursor: repositories, saved contexts and owners from the scope name lookup, paths and symbol names from code
 * completion, packages from package completion, advisories from advisory completion. Other fields have fixed lists in the editor or no value
 * completion.
 */
async function complete(scope: SecurityScope, field: string, prefix: string, signal: AbortSignal): Promise<Completion[]> {
  const name = canonicalField(field);
  if (name === 'repo' || name === 'context') {
    const value = await scope.run(
      (signal) =>
        responseData(
          browserScopeNames({
            client: scope.client,
            signal,
            query: {
              prefix: prefix.replace(/^\^/, '').replace(/\\(.)/g, '$1'),
              target: name === 'repo' ? 'Repositories' : 'Contexts',
              limit: 20,
            },
          }),
        ),
      signal,
    );
    return value.matches.map((match) => ({ label: match.name, detail: match.owner ? ownerLabels[match.owner] : undefined }));
  }
  if (name === 'org') {
    const value = await scope.run(
      (signal) => responseData(browserScopeNames({ client: scope.client, signal, query: { prefix, target: 'Owners', limit: 20 } })),
      signal,
    );
    return value.matches.map((match) => ({ label: match.name, detail: repositoryCount(number(match.repositoryCount ?? 0)) }));
  }
  if (name === 'file' || name === 'sym') {
    const value = await scope.run(
      (signal) =>
        responseData(
          browserCompleteCode({
            client: scope.client,
            signal,
            query: {
              field: name === 'file' ? 'Path' : 'Symbol',
              prefix: name === 'file' ? prefix.replace(/^\^/, '').replace(/\\(.)/g, '$1') : prefix,
              limit: 20,
            },
          }),
        ),
      signal,
    );
    return value.suggestions.map((label) => ({ label }));
  }
  if (name === 'depends_on') return dependencies(scope, prefix, signal);
  if (name === 'affected_by') return advisories(scope, prefix, signal);
  return [];
}

/**
 * affected_by: values: advisory IDs whose ID or alias starts with the prefix, those with open findings in searchable repositories first.
 * Without a prefix, the advisories with open findings in searchable repositories, most affected repositories first.
 */
async function advisories(scope: SecurityScope, prefix: string, signal: AbortSignal): Promise<Completion[]> {
  const value = await scope.run(
    (signal) =>
      responseData(
        browserSecurityAdvisoryCompletions({
          client: scope.client,
          signal,
          query: { purpose: 'SearchScope', prefix: prefix || undefined, limit: 20 },
        }),
      ),
    signal,
  );
  return [...value.suggestions]
    .sort((a, b) => Number(b.marker === 'Yes') - Number(a.marker === 'Yes'))
    .map((item) => ({ label: item.displayId, detail: [item.matchedToken, item.title].filter(Boolean).join(' · ') || undefined }));
}

/**
 * depends_on: values: ecosystems while the slash is missing (with packages named by the typed text in any ecosystem), then the
 * ecosystem's most used packages until a name is typed, then its package names, then after @ the package's installed versions. A
 * version typed without @ is offered after @. The server inserts ecosystem/name[@version]; after an operator, `,` or `||` the
 * versions complete the constraint's last clause and keep the text before it.
 */
async function dependencies(scope: SecurityScope, prefix: string, signal: AbortSignal): Promise<Completion[]> {
  const slash = prefix.indexOf('/');
  // The constraint starts at the first @ after the package name's first character, as the Gateway reads it.
  const at = slash >= 0 ? prefix.indexOf('@', slash + 2) : -1;
  const version = at > slash + 1;
  const constraint = version ? prefix.slice(at + 1) : '';
  const head = /^(?:.*(?:,|\|\|))?\s*(?:>=|<=|!=|~>|[<>=^~[(])?\s*/.exec(constraint)![0];
  const ecosystem = slash >= 0 ? ecosystemOf(prefix.slice(0, slash).toLowerCase()) : undefined;
  const name = slash < 0 ? prefix : prefix.slice(slash + 1, version ? at : undefined);
  const roots: Completion[] =
    slash >= 0
      ? []
      : ecosystems
          .filter((item) => ecosystemToken(item).startsWith(prefix.toLowerCase()))
          .map((item) => ({ label: `${ecosystemToken(item)}/`, detail: ecosystemNames[item], partial: true }));
  if ((slash >= 0 && !ecosystem) || (!name && !ecosystem)) return roots;
  // A version typed without @ is offered after @, as the Gateway reads it.
  const start = version ? -1 : name.search(/[<>=!^|,\s]|~(?=[\d>])/);
  if (start > 0 && name.slice(start).trim())
    return [
      {
        label: `${prefix.slice(0, slash + 1)}${name.slice(0, start).trimEnd()}@${name.slice(start).trim()}`,
        detail: 'Versions go after @',
        partial: true,
      },
    ];
  if (!name) {
    const used = await scope.run(
      (signal) =>
        responseData(browserPackageCompletions({ client: scope.client, signal, query: { purpose: 'SearchScope', ecosystem, limit: 20 } })),
      signal,
    );
    return used.suggestions.map((item) => ({ label: item.insertion, detail: repositoryCount(number(item.repositories ?? 0)) }));
  }
  const value = await scope.run(
    (signal) =>
      responseData(
        browserPackageCompletions({
          client: scope.client,
          signal,
          query: version
            ? { purpose: 'SearchScope', ecosystem, name, versionPrefix: constraint.slice(head.length), limit: 20 }
            : { purpose: 'SearchScope', ecosystem, prefix: name, limit: 20 },
        }),
      ),
    signal,
  );
  const label = (item: { insertion: string; version?: string | null }) =>
    head && item.version ? item.insertion.slice(0, item.insertion.length - item.version.length) + head + item.version : item.insertion;
  return [
    ...roots,
    ...value.suggestions.map((item) => ({ label: label(item), detail: version ? undefined : ecosystemNames[item.ecosystem] })),
  ];
}

const repositoryCount = (value: number) => `${value.toLocaleString('en-US')} ${value === 1 ? 'repository' : 'repositories'}`;

export const searchSource = { search, tally, readFile, history, removeHistory, clearHistory, complete };
