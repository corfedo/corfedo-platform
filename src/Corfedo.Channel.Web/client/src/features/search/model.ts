import type {
  BrowserContextOwner,
  BrowserSearchAttemptOutcome,
  BrowserCodeReadStatus,
  BrowserCodeResultType,
  BrowserCodeSearchStatus,
  BrowserCodeSymbolKind,
  BrowserSearchCoverageFailure,
  BrowserSearchCoverageState,
  BrowserSearchPartialReason,
} from '../../api/generated';
import type { ByteRange } from './ranges';

/*
 * The search page's view of the Web API search routes (Corfedo.Channel.Web/Search). Shapes and enum values are the API's;
 * 64-bit numbers are converted to numbers and file contents are decoded. Ranges are UTF-8 byte offsets (see ranges.ts).
 */

/** The values of `kind:` in the query text. */
export const symbolKinds = [
  'function',
  'method',
  'constructor',
  'class',
  'interface',
  'struct',
  'enum',
  'variable',
  'property',
  'constant',
  'type',
  'module',
  'trait',
  'macro',
  'resource',
] as const;

export type SearchRequest = {
  query: string;
  continuation?: string;
  /** Set for search-page submissions; the backend records a successful first page in the actor's history. */
  recordHistory: boolean;
  /** Asks for per-phase and per-node timings; the backend returns them only when the tenant setting allows the caller. */
  diagnostics?: boolean;
};

/** Where a search spent its time on the server, in microseconds. Engine times are absent when no engine page arrived. */
export type SearchAttempt = {
  nodeId?: string;
  outcome: BrowserSearchAttemptOutcome;
  leaseUs: number;
  gatewayQueueUs: number;
  callUs: number;
  engineQueueUs?: number;
  engineComputeUs?: number;
};
export type SearchDiagnostics = {
  phases: { prepareUs: number; executeUs: number; completeUs: number; totalUs: number };
  groups: { index: number; repositories: number; attempts: SearchAttempt[] }[];
};

export type { ByteRange };
export type LineRange = { start: number; end: number };
/** A count as shown: exact as a number, a lower bound with a trailing `+`. */
export const countText = (value: number, lowerBound: boolean) => `${value.toLocaleString('en-US')}${lowerBound ? '+' : ''}`;
export type ResultType = BrowserCodeResultType;

export type SourceChunk = { bytes: ByteRange; lines: LineRange; content: string; highlights: ByteRange[] };
export type ContentMatch = {
  /** Match ranges over the whole file. */
  ranges: ByteRange[];
  rangesTruncated: boolean;
  chunks: SourceChunk[];
  chunksTruncated: boolean;
};

export type FileResult = {
  kind: 'File';
  repositoryId: string;
  repository: string;
  /** The full commit the hit was read at. */
  revision?: string;
  path: string;
  /** Absent for hits without a content match, such as path results and files matched by filters only. */
  contentMatch?: ContentMatch;
  /** The engine's language label of the file. */
  language?: string;
};
export type SymbolResult = {
  kind: 'Symbol';
  repositoryId: string;
  repository: string;
  revision?: string;
  path: string;
  status?: BrowserCodeReadStatus;
  snippet?: string;
  symbol?: { name: string; kind: BrowserCodeSymbolKind; lines: LineRange };
  /** The engine's language label of the file, when the declaration was read. */
  language?: string;
};
export type RepositoryResult = { kind: 'Repository'; repositoryId: string; repository: string };
export type SearchResult = FileResult | SymbolResult | RepositoryResult;

export type IgnoredScope = { kind: 'Repository' | 'Context' | 'Organization'; value?: string; excluded: boolean };
/** The filter that names each kind of ignored selection. */
export const ignoredFields: Record<IgnoredScope['kind'], string> = { Repository: 'repo', Context: 'context', Organization: 'org' };
/** Repositories a depends_on: or affected_by: value left out because their dependency or vulnerability evidence could not decide them. */
export type ScopeExclusion = {
  qualifier: string;
  value: string;
  negated: boolean;
  reason: 'NotAnalysed' | 'Uncertain' | 'NoAccess';
  repositories: number;
  /** The first 20 excluded repositories, named in the page's repository table. */
  repositoryIds: string[];
};
/** A saved context the query's scope used, with its owner. */
export type ScopeContext = { contextId: string; name: string; owner: BrowserContextOwner };
/**
 * How many repositories the query's scope selects and excludes, the saved contexts it used, the selections it ignored and the undecided
 * repositories; returned with the first page.
 */
export type ResolvedScope = {
  includedCount: number;
  excludedCount: number;
  contexts: ScopeContext[];
  ignored: IgnoredScope[];
  exclusions: ScopeExclusion[];
  /**
   * The undecided repositories per qualifier (`depends_on`, `affected_by`) and reason, each counted once however many of its filters left
   * it out for that reason.
   */
  exclusionTotals: { qualifier: string; reason: ScopeExclusion['reason']; repositories: number }[];
};
export type RepositoryCoverage = {
  repositoryId: string;
  repository: string;
  state: BrowserSearchCoverageState;
  failure: BrowserSearchCoverageFailure;
  partialReasons: BrowserSearchPartialReason[];
};

/** A repository a page names, from its repository table. */
export type SearchRepository = {
  repositoryId: string;
  repository: string;
  host: string;
  provider: string;
  owner: string;
  name: string;
  archived: boolean;
  fork: boolean;
  public: boolean;
  dependencies: RepositoryDependency[];
};

/** The package versions behind a `depends_on:` match: installed versions newest first, or the declarations behind it without an installed one. */
export type RepositoryDependency = { value: string; package: string; installed: string[]; declared: string[] };

export type SearchPage = {
  status: BrowserCodeSearchStatus;
  resultType: ResultType;
  results: SearchResult[];
  execution?: { workUnits: number; artifactsExamined: number; partialReasons: BrowserSearchPartialReason[] };
  /** Every repository the page names: results, coverage, scope exclusions and exact negated `repo:` selectors. */
  repositoryTable: SearchRepository[];
  /** Partial and unavailable repositories only. */
  repositories: RepositoryCoverage[];
  coverage: { total: number; complete: number; partial: number; unavailable: number };
  scope?: ResolvedScope;
  outputTruncated: boolean;
  /** The query's texts that have only short or common words and were not searched, in query order. */
  unsearchedTexts: string[];
  continuation?: string;
  /** A symbol search's declarations in its whole scope, the same on every page; absent on other pages. */
  declarations?: DeclarationTotals;
  /** Request time measured by the browser. */
  elapsedMs: number;
  diagnostics?: SearchDiagnostics;
};

export type SyntaxFailure = { kind: 'syntax'; message: string };
export type ContinuationFailure = { kind: 'continuation' };
export type SearchFailure = SyntaxFailure | ContinuationFailure;
export type SearchResponse = { ok: true; page: SearchPage } | { ok: false; failure: SearchFailure };

/**
 * The files a search's text matches on all its pages, in total, per repository and per language, from the tally; type:symbol and
 * type:repo searches have none. An incomplete tally's counts are lower bounds; `notSearched` are repositories in scope it could not count.
 */
export type Tally = {
  files: number;
  /** Repositories with a matching file, by descending count. */
  repositories: { repositoryId: string; repository: string; files: number }[];
  /** Engine language labels with a matching file, by descending count. */
  languages: { language: string; files: number }[];
  complete: boolean;
  notSearched: { repositoryId: string; repository: string; failure: BrowserSearchCoverageFailure }[];
};

/** The declarations a symbol search matches in its whole scope, in total, per repository and per language. Incomplete totals are lower bounds. */
export type DeclarationTotals = {
  declarations: number;
  /** Repositories with a matching declaration, by descending count. */
  repositories: { repositoryId: string; repository: string; declarations: number }[];
  /** Engine language labels with a matching declaration, by descending count. */
  languages: { language: string; declarations: number }[];
  complete: boolean;
};

/** What the count line and the facets count, in total, per repository and per language; incomplete counts are lower bounds. */
export type Counts = {
  total: number;
  repositories: { repository: string; count: number }[];
  languages: { language: string; count: number }[];
  complete: boolean;
};

/** The counts of a page: a symbol page's declaration totals, otherwise the tally's files; none without either. */
export function pageCounts(page: SearchPage, tally?: Tally): Counts | undefined {
  if (page.resultType === 'Symbol') {
    const totals = page.declarations;
    return (
      totals && {
        total: totals.declarations,
        complete: totals.complete,
        repositories: totals.repositories.map((row) => ({ repository: row.repository, count: row.declarations })),
        languages: totals.languages.map((row) => ({ language: row.language, count: row.declarations })),
      }
    );
  }
  return (
    tally && {
      total: tally.files,
      complete: tally.complete,
      repositories: tally.repositories.map((row) => ({ repository: row.repository, count: row.files })),
      languages: tally.languages.map((row) => ({ language: row.language, count: row.files })),
    }
  );
}

export type SourceFile = {
  status: BrowserCodeReadStatus;
  repository: string;
  path: string;
  revision?: string;
  language?: string;
  /** The decoded file, invalid UTF-8 replaced. */
  text: string;
  /** The file was not valid UTF-8. */
  invalid: boolean;
  lineCount: number;
  truncated: boolean;
  /** The file is too large for the index to keep its content; only its size is known. */
  contentOmitted: boolean;
  sizeBytes: number;
};

export type HistoryEntry = {
  id: string;
  query: string;
  submittedAt: string;
};

/** A value suggestion; a partial one (an ecosystem prefix) is inserted without a trailing space and reopens completion. */
export type Completion = { label: string; detail?: string; marker?: string; partial?: boolean };
