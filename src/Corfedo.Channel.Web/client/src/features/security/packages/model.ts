import type {
  BrowserFindingOrigin,
  BrowserPackageAdvisory,
  BrowserPackageAffectingAdvisory,
  BrowserPackageOrigin,
  BrowserPackageUpgrade,
  BrowserPackageUse,
  BrowserPackageUsageVersion,
  BrowserPackageVersionFindings,
  BrowserPackageVersionKey,
  BrowserSecuritySeverity,
} from '../../../api/generated';
import { declaredReasons, displaySeverity, findingOrigins, plural, severities } from '../model';

// Pure helpers of the package page.

/** A commit or digest as its first 12 characters; other versions as they are. */
export const shortVersion = (text: string) =>
  /^([0-9a-f]{40}|[0-9a-f]{64}|sha256:[0-9a-f]{64})$/.test(text) ? text.replace(/^sha256:/, '').slice(0, 12) : text;

/** The highest of some severities, Critical first; undefined without any. */
export function highest(values: (BrowserSecuritySeverity | null | undefined)[]): BrowserSecuritySeverity | undefined {
  return values
    .filter((value): value is BrowserSecuritySeverity => !!value)
    .sort((a, b) => severities.indexOf(displaySeverity(a)) - severities.indexOf(displaySeverity(b)))[0];
}

/** Dotted versions compared part by part as numbers. */
export function compareVersions(a: string, b: string) {
  const left = a.split(/[.-]/).map(Number),
    right = b.split(/[.-]/).map(Number);
  for (let index = 0; index < Math.max(left.length, right.length); index++) {
    const difference = (left[index] || 0) - (right[index] || 0);
    if (difference) return difference;
  }
  return 0;
}

/** A version in use with the advisories that affect it, their highest severity and the version's upgrade candidate. */
export type VersionEntry = {
  version: BrowserPackageUsageVersion;
  heading?: string;
  advisories: BrowserPackageAdvisory[];
  severity?: BrowserSecuritySeverity;
  upgrade?: BrowserPackageUpgrade;
  upgradePending: boolean;
};

const groupOrder: BrowserPackageOrigin[] = ['Installed', 'Declared', 'Action'];
const groupHeadings: Record<BrowserPackageOrigin, string | undefined> = {
  Installed: undefined,
  Declared: 'Declared versions',
  Action: 'Workflow references',
};
const rank = (severity?: BrowserSecuritySeverity) => (severity ? severities.indexOf(displaySeverity(severity)) : severities.length);

/** Whether findings of `origin` and `subject` are of the version in use. */
const matches = (version: BrowserPackageUsageVersion, origin: BrowserFindingOrigin, subject: string) =>
  subject === version.subject && findingOrigins(version.origin).includes(origin);

/**
 * The rows of the versions table: installed versions, then declared constraints and workflow references under their group heading; within a
 * group, affected versions first by highest severity, then newest first. A version's advisories and upgrade are those of findings with its
 * subject and a matching origin.
 */
export function versionEntries(versions: BrowserPackageUsageVersion[], findings: BrowserPackageVersionFindings[]): VersionEntry[] {
  return versions
    .map((version) => {
      const matched = findings.filter((item) => matches(version, item.origin, item.subject));
      const advisories = [...new Map(matched.flatMap((item) => item.advisories).map((item) => [item.advisory.groupId, item])).values()];
      return {
        version,
        heading: groupHeadings[version.origin],
        advisories,
        severity: highest(advisories.map((item) => item.advisory.severity)),
        upgrade: matched.find((item) => item.upgrade)?.upgrade ?? undefined,
        upgradePending: matched.some((item) => item.upgradePending),
      };
    })
    .sort(
      (a, b) =>
        groupOrder.indexOf(a.version.origin) - groupOrder.indexOf(b.version.origin) ||
        rank(a.severity) - rank(b.severity) ||
        compareVersions(b.version.text.replace(/^\D+/, ''), a.version.text.replace(/^\D+/, '')) ||
        a.version.text.localeCompare(b.version.text),
    );
}

/** What the version upgrades to: the candidate, "Not checked yet" while it is evaluated, or removal for malware; undefined otherwise. */
export function upgradeText(entry: VersionEntry) {
  if (entry.upgrade) return entry.upgrade.candidate;
  if (entry.upgradePending) return 'Not checked yet';
  if (entry.advisories.some((item) => item.advisory.classification === 'Malware')) return 'Remove the package';
  return undefined;
}

/** The package's affecting advisories, or those of one version in use. */
export const affecting = (advisories: BrowserPackageAffectingAdvisory[], version?: BrowserPackageUsageVersion) =>
  version ? advisories.filter((item) => item.versions.some((key) => matches(version, key.origin, key.subject))) : advisories;

/** The versions an advisory affects, the first and how many others: "12.66.0 +3". */
export function affectedVersionsText(keys: BrowserPackageVersionKey[]) {
  if (keys.length === 0) return '';
  return keys.length === 1
    ? shortVersion(keys[0].subject)
    : `${shortVersion(keys[0].subject)} +${(keys.length - 1).toLocaleString('en-US')}`;
}

const fileName = (path: string) => path.slice(path.lastIndexOf('/') + 1);

/**
 * A use text in two parts: `lead` truncates first while `tail`, which names the file and starts with its separator, stays visible.
 * The text is `lead` followed by `tail`.
 */
export type UseParts = { lead: string; tail?: string };

export const joinParts = ({ lead, tail }: UseParts) => lead + (tail ?? '');

/**
 * How one use is used: "Direct · uv.lock", "Transitive via openai → httpx · uv.lock", "Declared in requirements.txt · no lockfile" (why
 * the declaration has no installed version, when its ecosystem has a lockfile format) or the workflow that uses an action.
 */
export function useParts(use: Pick<BrowserPackageUse, 'origin' | 'directness' | 'via' | 'path' | 'declaredReason'>): UseParts {
  if (use.origin === 'Action') return { lead: `Used in ${use.path}` };
  if (use.origin === 'Declared') {
    const reason = use.declaredReason ? declaredReasons[use.declaredReason] : undefined;
    return { lead: 'Declared in', tail: ` ${use.path}${reason ? ` · ${reason}` : ''}` };
  }
  const tail = ` · ${fileName(use.path)}`;
  if (use.directness === 'Direct') return { lead: 'Direct', tail };
  if (use.directness === 'Transitive') return { lead: use.via.length ? `Transitive via ${use.via.join(' → ')}` : 'Transitive', tail };
  return { lead: 'Directness unknown', tail };
}

export const useText = (use: Pick<BrowserPackageUse, 'origin' | 'directness' | 'via' | 'path' | 'declaredReason'>) =>
  joinParts(useParts(use));

const kindWords = (use: Pick<BrowserPackageUse, 'origin' | 'directness'>) =>
  use.origin === 'Action'
    ? 'workflow'
    : use.origin === 'Declared'
      ? 'declared'
      : use.directness === 'Unknown'
        ? 'directness unknown'
        : use.directness.toLowerCase();

/** A repository's uses in one line: "2 files · direct, transitive", or "3 uses · transitive · uv.lock" when they share one file. */
export function usesSummaryParts(uses: Pick<BrowserPackageUse, 'origin' | 'directness' | 'path'>[]): UseParts {
  const files = new Set(uses.map((use) => use.path));
  const kinds = [...new Set(uses.map(kindWords))].join(', ');
  return files.size > 1
    ? { lead: `${plural(files.size, 'file', 'files')} · ${kinds}` }
    : { lead: `${plural(uses.length, 'use', 'uses')} · ${kinds}`, tail: ` · ${fileName(uses[0].path)}` };
}

export const usesSummary = (uses: Pick<BrowserPackageUse, 'origin' | 'directness' | 'path'>[]) => joinParts(usesSummaryParts(uses));
