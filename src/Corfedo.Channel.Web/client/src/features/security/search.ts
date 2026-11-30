import { oneOf } from '../../routes/search';
import { decodePreview } from '../search/url';
import { ecosystems, ecosystemToken, parseDependencyToken, parseFindingToken, parsePackageFilter, severities } from './model';

const id = /^[1-9][0-9]{0,18}$/;
const advisoryId = /^[A-Za-z0-9._:-]{1,128}$/;
const cursor = /^[A-Za-z0-9._~=+/-]{1,2048}$/;
const decimal = (value: unknown) => (typeof value === 'string' && id.test(value) ? value : undefined);
const text = (value: unknown, max = 256) => (typeof value === 'string' && value.length > 0 && value.length <= max ? value : undefined);
/** A comma-separated list keeping only known values; empty becomes undefined. */
function list(values: readonly string[], raw: unknown) {
  if (typeof raw !== 'string') return undefined;
  const kept = [...new Set(raw.split(',').filter((value) => values.includes(value)))];
  return kept.length ? kept.join(',') : undefined;
}

/**
 * A `preview` of a security page or repository tab: a finding, an advisory, a use of a package or a source file, the kinds the panel
 * reaches from findings, advisories and dependencies.
 */
export function securityPreview(value: unknown) {
  if (typeof value !== 'string' || value.length > 4096) return undefined;
  const valid = value.startsWith('finding.')
    ? !!parseFindingToken(value)
    : value.startsWith('advisory.')
      ? /^advisory\.[A-Za-z0-9._:-]{1,128}$/.test(value)
      : value.startsWith('dependency.')
        ? !!parseDependencyToken(value)
        : decodePreview(value)?.kind === 'source';
  return valid ? value : undefined;
}

export const findingStateValues = ['open', 'uncertain', 'dismissed', 'resolved'] as const;
export const severityValues = severities.map((severity) => severity.toLowerCase());
export const classificationValues = ['vulnerability', 'malware', 'withdrawn'] as const;
export const ecosystemValues = ecosystems.map(ecosystemToken);
/** Free text of the findings queue: 3–256 characters after trimming. */
export const findingText = (value: unknown) => {
  const trimmed = typeof value === 'string' ? value.trim() : '';
  return trimmed.length >= 3 && trimmed.length <= 256 ? trimmed : undefined;
};

// Filters follow SecurityFindingFilter: states, severities and classifications are lists (any value matches); ecosystem,
// package, version, upgrade, advisory and repository take one value. `version` is an exact version, declared constraint or
// action ref and needs `package`; `upgrade` is a candidate version of that package version and needs `version`. `state=all`
// is the removed default, which shows every state.
// `q` is free text matched against the advisory title and IDs, the package and its version, the repository and the manifest path.
export type FindingsSearch = {
  q?: string;
  state?: string;
  severity?: string;
  classification?: string;
  ecosystem?: string;
  package?: string;
  version?: string;
  upgrade?: string;
  advisory?: string;
  repository?: string;
  sort?: 'severity' | 'newest' | 'repository';
  cursor?: string;
  preview?: string;
};
export function findingsSearch(search: Record<string, unknown>): FindingsSearch {
  const pkg =
    typeof search.package === 'string' && search.package.length <= 600 && parsePackageFilter(search.package) ? search.package : undefined;
  const version = pkg ? text(search.version, 1024) : undefined;
  return {
    q: findingText(search.q),
    state: search.state === 'all' ? 'all' : list(findingStateValues, search.state),
    severity: list(severityValues, search.severity),
    classification: list(classificationValues, search.classification),
    ecosystem: oneOf(ecosystemValues, search.ecosystem),
    package: pkg,
    version,
    upgrade: version ? text(search.upgrade, 1024) : undefined,
    advisory: typeof search.advisory === 'string' && advisoryId.test(search.advisory) ? search.advisory : undefined,
    repository: decimal(search.repository),
    sort: oneOf(['severity', 'newest', 'repository'] as const, search.sort),
    cursor: typeof search.cursor === 'string' && cursor.test(search.cursor) ? search.cursor : undefined,
    preview: securityPreview(search.preview),
  };
}

export type AdvisoriesSearch = { q?: string; severity?: string; affected?: '1'; cursor?: string; preview?: string };
export function advisoriesSearch(search: Record<string, unknown>): AdvisoriesSearch {
  return {
    q: text(search.q),
    severity: list(severityValues, search.severity),
    affected: oneOf(['1'] as const, search.affected),
    cursor: typeof search.cursor === 'string' && cursor.test(search.cursor) ? search.cursor : undefined,
    preview: securityPreview(search.preview),
  };
}

// The repository Dependencies tab: `view=packages` lists all packages instead of the tree by project, the direct dependencies unless
// `all=1`; `q` is a package name substring, `ecosystem` one ecosystem and `vulnerable=1` only rows with open or uncertain findings;
// `cursor` pages All packages.
export type DependenciesSearch = {
  view?: 'packages';
  all?: '1';
  q?: string;
  ecosystem?: string;
  vulnerable?: '1';
  cursor?: string;
  preview?: string;
};
export function dependenciesSearch(search: Record<string, unknown>): DependenciesSearch {
  const q = typeof search.q === 'string' ? search.q.trim() : '';
  return {
    view: oneOf(['packages'] as const, search.view),
    all: oneOf(['1'] as const, search.all),
    q: q.length > 0 && q.length <= 256 ? q : undefined,
    ecosystem: oneOf(ecosystemValues, search.ecosystem),
    vulnerable: oneOf(['1'] as const, search.vulnerable),
    cursor:
      typeof search.cursor === 'string' && search.cursor.length <= 4096 && /^[A-Za-z0-9_.-]+$/.test(search.cursor)
        ? search.cursor
        : undefined,
    preview: securityPreview(search.preview),
  };
}

// The package directory: `q` matches a prefix or substring of the name, `findings=1` keeps packages with open or uncertain findings.
export type PackagesSearch = { q?: string; ecosystem?: string; findings?: '1'; cursor?: string };
export function packagesSearch(search: Record<string, unknown>): PackagesSearch {
  const q = typeof search.q === 'string' ? search.q.trim() : '';
  return {
    q: q.length > 0 && q.length <= 256 ? q : undefined,
    ecosystem: oneOf(ecosystemValues, search.ecosystem),
    findings: oneOf(['1'] as const, search.findings),
    cursor:
      typeof search.cursor === 'string' && search.cursor.length <= 4096 && /^[A-Za-z0-9_.-]+$/.test(search.cursor)
        ? search.cursor
        : undefined,
  };
}

/** `version` narrows the repositories to one version, declared constraint or action ref; `cursor` pages them; `preview` is the open use. */
export type PackageSearch = { version?: string; cursor?: string; preview?: string };
export const packageSearch = (search: Record<string, unknown>): PackageSearch => ({
  version: text(search.version, 1024),
  cursor:
    typeof search.cursor === 'string' && search.cursor.length <= 4096 && /^[A-Za-z0-9_.-]+$/.test(search.cursor)
      ? search.cursor
      : undefined,
  preview: securityPreview(search.preview),
});

/** The finding and advisory pages keep only their preview in the URL. */
export type DetailSearch = { preview?: string };
export const detailSearch = (search: Record<string, unknown>): DetailSearch => ({ preview: securityPreview(search.preview) });
