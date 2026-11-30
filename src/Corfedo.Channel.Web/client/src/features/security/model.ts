import type {
  BrowserAdvisory,
  BrowserAdvisoryAttribution,
  BrowserAdvisoryDatabase,
  BrowserAdvisoryLicence,
  BrowserAdvisoryMember,
  BrowserAdvisorySuggestion,
  BrowserAffectedRange,
  BrowserDeclaredReason,
  BrowserDependencyEcosystem,
  BrowserFindingOrigin,
  BrowserFindingResolution,
  BrowserMatchKind,
  BrowserPackageOrigin,
  BrowserSecurityClassification,
  BrowserPackageSuggestion,
  BrowserSecurityCoverageCategory,
  BrowserSecurityCoverageCount,
  BrowserSecurityCoverageKind,
  BrowserSecurityFinding,
  BrowserSecurityFindingDetail,
  BrowserSecuritySeverity,
} from '../../api/generated';
import type { ContextReference } from '../../components/corfedo/Context';
import { previewToken } from '../search/url';

// Pure helpers of the security pages: ecosystem and reference tokens, ranges and CVSS in reading form, advisory text selection and
// the finding timeline.

/** Severity bands in display and sort order; NotCalculated displays as Unknown with its reason. */
export type Severity = 'Critical' | 'High' | 'Medium' | 'Low' | 'None' | 'Unknown';
export const severities: readonly Severity[] = ['Critical', 'High', 'Medium', 'Low', 'None', 'Unknown'];
export const displaySeverity = (severity: BrowserSecuritySeverity): Severity => (severity === 'NotCalculated' ? 'Unknown' : severity);
/** The Web API severities a displayed band filters on. */
export const severityFilter = (severity: Severity): BrowserSecuritySeverity[] =>
  severity === 'Unknown' ? ['Unknown', 'NotCalculated'] : [severity];

export const ecosystems: readonly BrowserDependencyEcosystem[] = [
  'Npm',
  'Cargo',
  'Pypi',
  'Maven',
  'Nuget',
  'Go',
  'Rubygems',
  'Packagist',
  'Pub',
  'Hex',
  'Hackage',
  'Swift',
  'Vcpkg',
  'Conan',
  'Docker',
  'Gradle',
  'Terraform',
  'GithubActions',
  'Pulumi',
];
/**
 * Why a declared use has no installed version, in lower case for joining. An ecosystem without a lockfile format has nothing to
 * explain.
 */
export const declaredReasons: Record<BrowserDeclaredReason, string | undefined> = {
  NoLockfile: 'no lockfile',
  NotMatchedToLockfile: 'not matched to a lockfile',
  NotResolved: 'not resolved in the lockfile',
  NoLockfileFormat: undefined,
};

export const ecosystemNames: Record<BrowserDependencyEcosystem, string> = {
  Npm: 'npm',
  Cargo: 'Cargo',
  Pypi: 'PyPI',
  Maven: 'Maven',
  Nuget: 'NuGet',
  Go: 'Go',
  Rubygems: 'RubyGems',
  Packagist: 'Packagist',
  Pub: 'Pub',
  Hex: 'Hex',
  Hackage: 'Hackage',
  Swift: 'Swift',
  Vcpkg: 'vcpkg',
  Conan: 'Conan',
  Docker: 'Docker',
  Gradle: 'Gradle',
  Terraform: 'Terraform',
  GithubActions: 'GitHub Actions',
  Pulumi: 'Pulumi',
};
/** The ecosystem's token in URLs and node tokens, as the server writes it (PackageNames.Token). */
export const ecosystemToken = (ecosystem: BrowserDependencyEcosystem) =>
  ecosystem === 'GithubActions' ? 'github-actions' : ecosystem.toLowerCase();
export const ecosystemOf = (token: string) => ecosystems.find((ecosystem) => ecosystemToken(ecosystem) === token);

export type PackageKey = { ecosystem: BrowserDependencyEcosystem; name: string };
/** The package page token: the ecosystem token, a dot, then the canonical name (no ecosystem token contains a dot). */
export const packageToken = ({ ecosystem, name }: PackageKey) => `${ecosystemToken(ecosystem)}.${name}`;
export function parsePackageToken(token: string): PackageKey | undefined {
  const dot = token.indexOf('.');
  const ecosystem = dot > 0 ? ecosystemOf(token.slice(0, dot)) : undefined;
  const name = token.slice(dot + 1);
  return ecosystem && name.length > 0 && name.length <= 512 ? { ecosystem, name } : undefined;
}
/** The findings queue package filter: the ecosystem token, a slash, then the canonical name. */
export const packageFilter = ({ ecosystem, name }: PackageKey) => `${ecosystemToken(ecosystem)}/${name}`;
/** A package completion as a findings filter value, named with its ecosystem. */
export const packageChoice = (suggestion: Pick<BrowserPackageSuggestion, 'ecosystem' | 'canonicalName' | 'displayName'>) => ({
  value: packageFilter({ ecosystem: suggestion.ecosystem, name: suggestion.canonicalName }),
  label: `${suggestion.displayName} (${ecosystemNames[suggestion.ecosystem]})`,
});
/** An advisory completion as a findings filter value; an alias that matched is named beside the display ID. */
export const advisoryChoice = (suggestion: Pick<BrowserAdvisorySuggestion, 'displayId' | 'matchedToken'>) => ({
  value: suggestion.displayId,
  label: suggestion.matchedToken ? `${suggestion.displayId} (${suggestion.matchedToken})` : suggestion.displayId,
});
export function parsePackageFilter(value: string): PackageKey | undefined {
  const slash = value.indexOf('/');
  const ecosystem = slash > 0 ? ecosystemOf(value.slice(0, slash)) : undefined;
  const name = value.slice(slash + 1);
  return ecosystem && name ? { ecosystem, name } : undefined;
}

const base64url = {
  encode: (value: string) =>
    btoa(String.fromCharCode(...new TextEncoder().encode(value)))
      .replace(/\+/g, '-')
      .replace(/\//g, '_')
      .replace(/=+$/, ''),
  decode: (value: string) => {
    try {
      return new TextDecoder('utf-8', { fatal: true }).decode(
        Uint8Array.from(atob(value.replace(/-/g, '+').replace(/_/g, '/')), (char) => char.charCodeAt(0)),
      );
    } catch {
      return undefined;
    }
  },
};
const id = /^[1-9][0-9]{0,18}$/;

export type FindingKey = { repositoryId: string; findingId: string };
/** The composite finding reference token. */
export const findingToken = ({ repositoryId, findingId }: FindingKey) =>
  `finding.${base64url.encode(JSON.stringify({ r: repositoryId, f: findingId }))}`;
export function parseFindingToken(token: string): FindingKey | undefined {
  if (!token.startsWith('finding.') || token.length > 2048) return undefined;
  try {
    const { r, f } = JSON.parse(base64url.decode(token.slice(8)) ?? '') as Record<string, unknown>;
    return typeof r === 'string' && id.test(r) && typeof f === 'string' && id.test(f) ? { repositoryId: r, findingId: f } : undefined;
  } catch {
    return undefined;
  }
}
/**
 * One use of a package in a repository: its file, package, origin and text (version, constraint or ref), with the location of one of
 * several copies, and the ordinal and revision of the row it was selected from, which pick that instance while the build serves.
 */
export type UseKey = {
  repositoryId: string;
  path: string;
  ecosystem: BrowserDependencyEcosystem;
  name: string;
  origin: BrowserPackageOrigin;
  text: string;
  location?: string;
  ordinal?: number;
  revision?: string;
};
const origins: readonly BrowserPackageOrigin[] = ['Installed', 'Declared', 'Action'];
/** The composite `dependency` reference token of a use; the name is canonical. */
export const dependencyToken = ({ repositoryId, path, ecosystem, name, origin, text, location, ordinal, revision }: UseKey) =>
  `dependency.${base64url.encode(
    JSON.stringify({
      r: repositoryId,
      p: path,
      e: ecosystemToken(ecosystem),
      n: name,
      o: origin,
      t: text,
      ...(location ? { l: location } : {}),
      ...(ordinal !== undefined && revision ? { i: ordinal, v: revision } : {}),
    }),
  )}`;
export function parseDependencyToken(token: string): UseKey | undefined {
  if (!token.startsWith('dependency.') || token.length > 2048) return undefined;
  try {
    const { r, p, e, n, o, t, l, i, v } = JSON.parse(base64url.decode(token.slice(11)) ?? '') as Record<string, unknown>;
    const ecosystem = typeof e === 'string' ? ecosystemOf(e) : undefined;
    if (
      typeof r !== 'string' ||
      !id.test(r) ||
      typeof p !== 'string' ||
      !p ||
      !ecosystem ||
      typeof n !== 'string' ||
      !n ||
      !origins.includes(o as BrowserPackageOrigin) ||
      typeof t !== 'string'
    )
      return undefined;
    return {
      repositoryId: r,
      path: p,
      ecosystem,
      name: n,
      origin: o as BrowserPackageOrigin,
      text: t,
      location: typeof l === 'string' && l ? l : undefined,
      ...(Number.isSafeInteger(i) && (i as number) >= 0 && typeof v === 'string' && v ? { ordinal: i as number, revision: v } : {}),
    };
  } catch {
    return undefined;
  }
}
export const advisoryToken = (advisory: string) => `advisory.${advisory}`;
export const repositoryToken = (repositoryId: string) => `repository.${repositoryId}`;

/** The references "Ask Corfedo" attaches for a finding, an advisory and a package or one of its versions. */
export function findingReference(finding: BrowserSecurityFinding): ContextReference {
  const label = `${finding.advisory.advisoryId} · ${finding.packageName} ${finding.subject}`.slice(0, 512);
  return {
    source: `finding:${finding.repositoryId}/${finding.findingId}`,
    kind: 'finding',
    label,
    title: `${finding.advisory.title ?? finding.advisory.advisoryId} in ${finding.repositoryName}`,
    target: { kind: 'finding', repositoryId: finding.repositoryId, findingId: finding.findingId, label },
  };
}
export const advisoryReference = (advisoryId: string, title?: string | null): ContextReference => ({
  source: `advisory:${advisoryId}`,
  kind: 'advisory',
  label: advisoryId,
  title: title ? `${advisoryId} · ${title}` : advisoryId,
  target: { kind: 'advisory', advisoryId, label: advisoryId },
});
export function packageReference(pkg: PackageKey, version?: string): ContextReference {
  const label = version ? `${pkg.name} ${version}` : pkg.name;
  return {
    source: `package:${packageFilter(pkg)}${version ? `@${version}` : ''}`,
    kind: 'package',
    label,
    title: `${ecosystemNames[pkg.ecosystem]} package ${pkg.name}${version ? ` ${version}` : ''}`,
    target: { kind: 'package', ecosystem: pkg.ecosystem, packageName: pkg.name, version, label },
  };
}
/** One affected range's intervals in reading form: "2.4.1 only", "< 4.17.21", ">= 2.0.0, < 2.15.0"; a Git range is "commit range". */
function rangeIntervals(range: BrowserAffectedRange) {
  if (range.kind === 'Git') return ['commit range'];
  const parts: string[] = [];
  let introduced: string | undefined;
  const lower = () => (introduced && introduced !== '0' ? `>= ${introduced}` : undefined);
  for (const event of range.events) {
    if (event.kind === 'Introduced') {
      if (introduced !== undefined) parts.push(lower() ?? 'all versions');
      introduced = event.value;
    } else if (event.kind === 'Fixed') {
      parts.push([lower(), `< ${event.value}`].filter(Boolean).join(', '));
      introduced = undefined;
    } else if (event.kind === 'LastAffected') {
      parts.push(event.value === introduced ? `${event.value} only` : [lower(), `<= ${event.value}`].filter(Boolean).join(', '));
      introduced = undefined;
    }
  }
  if (introduced !== undefined) parts.push(lower() ?? 'all versions');
  return parts;
}
export const rangeText = (range: BrowserAffectedRange) => rangeIntervals(range).join('; ');
/** Ranges joined in reading form, or the listed versions when the entry publishes no range. */
export const affectedText = (ranges: BrowserAffectedRange[], versions: string[] = []) =>
  ranges.length ? ranges.map(rangeText).filter(Boolean).join('; ') : versions.join(', ');
/**
 * The preview of a repository file at a commit, or at the current build without one, when the actor can read the repository's code.
 * Every file of a build opens, lockfiles included.
 */
export const fileToken = (repositoryId: string, path: string, commit: string | undefined, readable: boolean) =>
  readable ? previewToken({ kind: 'source', repositoryId, path, commit }) : undefined;
/**
 * Several affected entries in reading form, each interval or listed version once: members of one advisory often publish
 * the same range. An entry without ranges contributes its listed versions.
 */
export const entriesAffectedText = (entries: { ranges: BrowserAffectedRange[]; versions?: string[] }[]) =>
  [...new Set(entries.flatMap((entry) => (entry.ranges.length ? entry.ranges.flatMap(rangeIntervals) : (entry.versions ?? []))))].join(
    '; ',
  );

/** CVSS 3.x base metric names and values by vector abbreviation, from the CVSS specification. */
const impact = { H: 'High', L: 'Low', N: 'None' };
const cvss3: Record<string, [string, Record<string, string>]> = {
  AV: ['Attack vector', { N: 'Network', A: 'Adjacent', L: 'Local', P: 'Physical' }],
  AC: ['Attack complexity', { L: 'Low', H: 'High' }],
  PR: ['Privileges required', { N: 'None', L: 'Low', H: 'High' }],
  UI: ['User interaction', { N: 'None', R: 'Required' }],
  S: ['Scope', { U: 'Unchanged', C: 'Changed' }],
  C: ['Confidentiality', impact],
  I: ['Integrity', impact],
  A: ['Availability', impact],
};
/** A CVSS 3.x vector's version and base metrics by name; undefined for other vectors, which are shown as text. */
export function cvssMetrics(vector: string): { version: string; metrics: { label: string; value: string }[] } | undefined {
  const match = /^CVSS:(3\.[01])\/(.+)$/.exec(vector);
  if (!match) return undefined;
  const metrics = match[2].split('/').flatMap((part) => {
    const [key, value] = part.split(':');
    const metric = cvss3[key];
    return metric ? [{ label: metric[0], value: metric[1][value] ?? value }] : [];
  });
  return { version: match[1], metrics };
}

/** Why an advisory's severity is Unknown: the vector versions its members publish but no score is calculated for. */
export function unscoredReason(advisory: Pick<BrowserAdvisory, 'members'>) {
  const types = new Set(advisory.members.flatMap((member) => member.vectors.map((vector) => vector.type)));
  return types.has('CVSS_V4') ? 'CVSS v4 not calculated' : types.has('CVSS_V2') ? 'CVSS v2 not calculated' : undefined;
}

/** The member whose description and references the pages show: the title source, else the first active member. */
export function describingMember(advisory: Pick<BrowserAdvisory, 'advisory' | 'members'>): BrowserAdvisoryMember | undefined {
  const source = advisory.advisory.titleSource?.osvId;
  return (
    advisory.members.find((member) => member.source.osvId === source) ??
    advisory.members.find((member) => member.active) ??
    advisory.members[0]
  );
}
export const memberText = (member?: BrowserAdvisoryMember) => member?.details || member?.summary || '';

export const databaseNames: Record<BrowserAdvisoryDatabase, string> = {
  Ghsa: 'GitHub Advisory Database',
  Pysec: 'PyPA Advisory Database',
  Go: 'Go Vulnerability Database',
  Psf: 'Python Software Foundation',
  Osv: 'OSV',
  Eef: 'Erlang Ecosystem Foundation',
  Rustsec: 'RustSec Advisory Database',
  Hsec: 'Haskell Security Advisories',
  Gsd: 'Global Security Database',
  Mal: 'OpenSSF Malicious Packages',
};
export const licenceNames: Record<BrowserAdvisoryLicence, string> = { CcBy40: 'CC-BY-4.0', Cc010: 'CC0-1.0', Apache20: 'Apache-2.0' };
export const attributionName = (source: BrowserAdvisoryAttribution) => databaseNames[source.database];

/** What to do about a finding: the first fixed version, removal for malware, or no published fix. */
export function fixAdvice(
  fixedVersions: string[],
  classification: BrowserSecurityClassification,
): { kind: 'upgrade'; version: string } | { kind: 'remove' | 'none' } {
  return fixedVersions.length
    ? { kind: 'upgrade', version: fixedVersions[0] }
    : classification === 'Malware'
      ? { kind: 'remove' }
      : { kind: 'none' };
}

export const dependencyText = (finding: Pick<BrowserSecurityFinding, 'origin' | 'isDirect'>) =>
  finding.origin === 'Declared' || finding.origin === 'DeclaredRange'
    ? 'Declared'
    : finding.origin === 'ActionTag'
      ? 'Workflow'
      : finding.isDirect == null
        ? 'Unknown'
        : finding.isDirect
          ? 'Direct'
          : 'Transitive';

const uncertainReasons: Record<
  Exclude<NonNullable<BrowserSecurityFindingDetail['uncertainReason']>, 'DeclaredVersion' | 'ConditionalRange'>,
  string
> = {
  InstalledVersionInvalid: 'The installed version cannot be compared with the advisory ranges',
  AdvisoryBoundInvalid: 'The advisory has a version bound that cannot be read',
  MovingTag: 'Moving tag, so the resolved release is not recorded',
};

/**
 * Why a finding is uncertain. A declared version that is affected is uncertain when something outside the declaration can change
 * the version the build uses: a bare or supplied version, or a condition. A declared range whose every version is affected is
 * uncertain when it has a condition.
 */
export const uncertainText = (reason: NonNullable<BrowserSecurityFindingDetail['uncertainReason']>, subject: string) =>
  reason === 'DeclaredVersion'
    ? `Declared version ${subject} is affected. Check the version your build uses.`
    : reason === 'ConditionalRange'
      ? `Every version ${subject} allows is affected, but the declaration applies only under a condition.`
      : uncertainReasons[reason];

/** What a declared finding's declaration lacks: a lockfile that records the version the build uses. */
export const declaredText = 'Version not resolved';

/** A declared range with no findings whose allowed versions include vulnerable ones. */
export const partlyAffected = {
  label: 'Range allows affected versions',
  reason: 'Some versions this range allows have known vulnerabilities.',
} as const;

/** Usage origins joined to finding origins: Action is ActionTag, and Declared is also a declared range. */
export const findingOrigins = (origin: BrowserPackageOrigin): BrowserFindingOrigin[] =>
  origin === 'Installed' ? ['Installed'] : origin === 'Declared' ? ['Declared', 'DeclaredRange'] : ['ActionTag'];
/** The usage origin of a finding's subject. */
export const usageOrigin = (origin: BrowserFindingOrigin): BrowserPackageOrigin =>
  origin === 'Installed' ? 'Installed' : origin === 'ActionTag' ? 'Action' : 'Declared';

export type TimelineEntry = {
  at: string;
  kind: 'published' | 'updated' | 'detected' | 'dismissed' | 'resolved';
  source?: BrowserAdvisoryAttribution;
  manifest?: string;
  reason?: string;
  actor?: string;
  resolution?: BrowserFindingResolution | null;
};
const reasons = { FalsePositive: 'false positive', NotUsed: 'not used', RiskAccepted: 'risk accepted' } as const;
export const dismissalReason = (reason: keyof typeof reasons) => reasons[reason];

const resolutions: Record<BrowserFindingResolution, string> = {
  Build: 'Resolved: the latest indexed code no longer uses an affected version',
  Recheck: 'Resolved: a new check of the indexed code found no affected version',
  AdvisoryChanged: 'Resolved: the updated advisory no longer covers this version',
  AdvisoryWithdrawn: 'Resolved: the advisory was withdrawn',
};
/** The timeline text of a resolution, by what resolved the finding. */
export const resolutionText = (resolution?: BrowserFindingResolution | null) => (resolution ? resolutions[resolution] : 'Resolved');

/**
 * A finding's dated history, oldest first: each member's publication, the advisory's latest modification when later than every
 * publication, detection in the manifest, the dismissal and the resolution.
 */
export function findingTimeline(detail: BrowserSecurityFindingDetail, advisory?: Pick<BrowserAdvisory, 'members'>): TimelineEntry[] {
  const published = (advisory?.members ?? [])
    .filter((member) => member.published)
    .map((member): TimelineEntry => ({ at: member.published!, kind: 'published', source: member.source }));
  const latest = published.reduce<string | undefined>((max, entry) => (!max || entry.at > max ? entry.at : max), undefined);
  const entries: TimelineEntry[] = [
    ...published,
    ...(detail.advisoryModified && (!latest || detail.advisoryModified > latest)
      ? [{ at: detail.advisoryModified, kind: 'updated' as const }]
      : []),
    { at: detail.finding.firstDetectedAt, kind: 'detected', manifest: detail.finding.manifestPath },
    ...(detail.dismissal
      ? [
          {
            at: detail.dismissal.dismissedAt,
            kind: 'dismissed' as const,
            reason: dismissalReason(detail.dismissal.reason),
            actor: detail.dismissal.dismissedByName ?? 'a former member',
          },
        ]
      : []),
    ...(detail.resolvedAt ? [{ at: detail.resolvedAt, kind: 'resolved' as const, resolution: detail.resolution }] : []),
  ];
  return entries.sort((a, b) => a.at.localeCompare(b.at));
}

/** The calendar day of an ISO timestamp. */
export const day = (iso?: string | null) => (iso ? iso.slice(0, 10) : '');

/** The CWE attribution MITRE's terms of use require wherever weakness names or summaries appear. */
export const cweTermsUrl = 'https://cwe.mitre.org/about/termsofuse.html';
export const cweCopyright = 'CWE content © 2006–2026 The MITRE Corporation, used under the CWE Terms of Use';

const counted = (count: number, one: string, many: string) => `${count.toLocaleString('en-US')} ${count === 1 ? one : many}`;

// What each coverage detail says was not checked, in display order. Unsupported ecosystems and declared range files are worded together.
const gapText: Partial<Record<BrowserSecurityCoverageKind, (count: number) => string>> = {
  FilesNotParsed: (n) => `${counted(n, 'file', 'files')} could not be read`,
  NoVersion: (n) => `${counted(n, 'dependency', 'dependencies')} without a version`,
  UnresolvedVersionProperty: (n) => `${counted(n, 'version', 'versions')} set by properties the repository does not define`,
  InvalidVersion: (n) => `${counted(n, 'version', 'versions')} could not be read`,
  CommitOrDigestPin: (n) => `${counted(n, 'dependency', 'dependencies')} pinned to a commit or digest`,
  SymbolicReference: (n) => `${counted(n, 'dependency', 'dependencies')} referenced by a branch or other name`,
  GitOrUrlSource: (n) => `${counted(n, 'dependency', 'dependencies')} from git or URL sources`,
  OtherRegistry: (n) => `${counted(n, 'dependency', 'dependencies')} from other registries`,
  OwnershipNotEstablished: (n) => `${counted(n, 'manifest', 'manifests')} not matched to a lockfile`,
  ManifestsWithoutLockfile: (n) => `${counted(n, 'manifest', 'manifests')} without a lockfile`,
  ActionTagNameOnly: (n) => `${counted(n, 'action', 'actions')} checked by tag name only`,
  GitOnlyAdvisory: (n) => `${counted(n, 'dependency', 'dependencies')} with advisories that name only commits`,
  SuffixedAdvisories: (n) => `${counted(n, 'advisory', 'advisories')} for other registries not checked`,
  CatalogAlias: (n) => `${counted(n, 'version', 'versions')} from a version catalog`,
  ManagedOutsideCheckout: (n) => `${counted(n, 'version', 'versions')} managed outside the repository`,
  NotRecordedByLockfile: (n) => `${counted(n, 'dependency', 'dependencies')} whose lockfile records no version`,
  PartlyAffectedRanges: (n) => `${counted(n, 'range', 'ranges')} that allow affected versions`,
  UnclassifiedConstraint: (n) => `${counted(n, 'version', 'versions')} in a form that is not checked`,
};

// The wording of a kind without its own text, by its category.
const categoryText: Record<BrowserSecurityCoverageCategory, (count: number) => string> = {
  NotRead: (n) => `${counted(n, 'file', 'files')} could not be read`,
  Unsupported: (n) => `${counted(n, 'dependency', 'dependencies')} not supported`,
  NotIdentifiable: (n) => `${counted(n, 'dependency', 'dependencies')} without a version to check`,
  NotResolved: (n) => `${counted(n, 'dependency', 'dependencies')} whose version is not known`,
  GrammarNotEvaluated: (n) => `${counted(n, 'version', 'versions')} in a form that is not checked`,
};
// Kinds worded together by coverageGaps.
const combinedKinds: BrowserSecurityCoverageKind[] = [
  'UnsupportedPackages',
  'UnsupportedDeclared',
  'UnsupportedFiles',
  'DeclaredRangesNotEvaluated',
  'DeclaredRangeManifests',
];

/**
 * The coverage details other than evaluated subjects as one line of plain text per ecosystem, in the server's ecosystem order.
 * The line follows the ecosystem's name, which is not repeated.
 */
export function coverageGaps(details: BrowserSecurityCoverageCount[]): { ecosystem: BrowserDependencyEcosystem; text: string }[] {
  const byEcosystem = new Map<BrowserDependencyEcosystem, Map<BrowserSecurityCoverageKind, number>>();
  const categories = new Map<BrowserSecurityCoverageKind, BrowserSecurityCoverageCategory>();
  for (const detail of details) {
    if (detail.kind === 'EvaluatedSubjects') continue;
    const kinds = byEcosystem.get(detail.ecosystem) ?? new Map<BrowserSecurityCoverageKind, number>();
    kinds.set(detail.kind, Number(detail.count));
    byEcosystem.set(detail.ecosystem, kinds);
    if (detail.category) categories.set(detail.kind, detail.category);
  }
  return [...byEcosystem]
    .map(([ecosystem, kinds]) => {
      const packages = kinds.get('UnsupportedPackages') ?? 0,
        declared = kinds.get('UnsupportedDeclared') ?? 0,
        files = kinds.get('UnsupportedFiles') ?? 0;
      const parts: string[] = [];
      if (packages + declared + files > 0) {
        const what = [
          packages > 0 && counted(packages, 'package', 'packages'),
          declared > 0 && counted(declared, 'declared dependency', 'declared dependencies'),
        ]
          .filter(Boolean)
          .join(' and ');
        parts.push(
          `vulnerability matching not supported, ${what || 'dependencies'}${files > 0 ? ` in ${counted(files, 'file', 'files')}` : ''} not checked`,
        );
      }
      const ranges = kinds.get('DeclaredRangesNotEvaluated') ?? 0,
        rangeFiles = kinds.get('DeclaredRangeManifests') ?? 0;
      if (ranges > 0)
        parts.push(
          `${counted(ranges, 'declared version', 'declared versions')}${rangeFiles > 0 ? ` in ${counted(rangeFiles, 'file', 'files')}` : ''} not checked`,
        );
      for (const [kind, text] of Object.entries(gapText) as [BrowserSecurityCoverageKind, (count: number) => string][]) {
        const count = kinds.get(kind);
        if (count) parts.push(text(count));
      }
      for (const [kind, count] of kinds) {
        const category = categories.get(kind);
        if (!gapText[kind] && !combinedKinds.includes(kind) && category) parts.push(categoryText[category](count));
      }
      return { ecosystem, text: parts.join(' · ') };
    })
    .filter((gap) => gap.text.length > 0);
}

export const capitalize = <T extends string>(value: string) => (value[0].toUpperCase() + value.slice(1)) as T;
export const plural = (count: number | string, one: string, many: string) =>
  `${Number(count).toLocaleString('en-US')} ${Number(count) === 1 ? one : many}`;

export const severityOptions = severities.map((severity) => ({ value: severity.toLowerCase(), label: severity }));
