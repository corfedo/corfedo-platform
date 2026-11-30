import type {
  BrowserAdvisoryCheck,
  BrowserDependencyDirectness,
  BrowserDependencyEcosystem,
  BrowserDependencyKind,
  BrowserDependencyMatch,
  BrowserDependencyProject,
  BrowserDependencyProjectKind,
  BrowserDependencyReferenceKind,
  BrowserDependencySourceKind,
  BrowserDependencyTreeGroup,
  BrowserDependencyTreeRow,
  BrowserDependencyUse,
  BrowserRepositoryDependencyFile,
  BrowserRepositoryDependencyRow,
  BrowserRepositoryDependencyUse,
  BrowserSecurityState,
} from '../../../api/generated';
import { declaredReasons, ecosystemNames, partlyAffected } from '../../security/model';

// Pure helpers of the Dependencies tab: row keys by path, the rows a link
// reveals, the tree a filter shows, and labels.

/**
 * A row's key is its path from the project: the project, then a segment per row (`i:` a lockfile instance, `r:` a requirement, `g:`
 * a group of the packages no direct package reaches). Rows of one package under different parents have different keys, so
 * expanding or collapsing one never changes another.
 */
export const projectKey = (kind: BrowserDependencyProjectKind, path?: string | null) => `${kind}:${path ?? ''}`;
const separator = '\n';
export const childKey = (parent: string, segment: string) => parent + separator + segment;
export const rowSegment = (row: Pick<BrowserDependencyTreeRow, 'kind' | 'path' | 'ordinal'>) =>
  row.kind === 'Package' ? `i:${row.ordinal}` : `r:${row.ordinal}`;
export const groupSegment = (group: BrowserDependencyTreeGroup) => `g:${group}`;

/** The packages no direct package reaches, by what the lockfile states about them. */
export const treeGroups: { group: BrowserDependencyTreeGroup; label: string; count: (project: BrowserDependencyProject) => number }[] = [
  { group: 'PathNotRecorded', label: 'Transitive, path not recorded', count: (project) => Number(project.pathNotRecorded) },
  { group: 'DirectnessUnknown', label: 'Directness unknown', count: (project) => Number(project.directnessUnknown) },
];

/** The group a package no direct package reaches is listed in, by its directness. */
export const directnessGroup = (directness?: BrowserDependencyDirectness | null): BrowserDependencyTreeGroup =>
  directness === 'Transitive' ? 'PathNotRecorded' : 'DirectnessUnknown';

/** A lockfile project without direct packages (local ones included) lists every package at its top level. */
export const withoutDirectPackages = (project: Pick<BrowserDependencyProject, 'kind' | 'directPackages'>) =>
  (project.kind === 'Locked' || project.kind === 'Lockfile') && Number(project.directPackages) === 0;

/** The parts of a row key: its project, the instances above it and its depth below the project. */
export function keyParts(key: string) {
  const [project, ...segments] = key.split(separator);
  const instances = segments.filter((segment) => segment.startsWith('i:')).map((segment) => Number(segment.slice(2)));
  return { project, instances, depth: segments.length };
}

/** The keys of every row above `key`, nearest last, the project first. */
export function ancestorKeys(key: string) {
  const parts = key.split(separator);
  return parts.slice(1).map((_, index) => parts.slice(0, index + 1).join(separator));
}

/** Two rows show the same package version of one file: the selected row's other places take the lighter tint. */
export const samePackage = (
  a: Pick<BrowserDependencyTreeRow, 'kind' | 'canonicalName' | 'text' | 'path' | 'ecosystem'>,
  b: Pick<BrowserDependencyTreeRow, 'kind' | 'canonicalName' | 'text' | 'path' | 'ecosystem'>,
) => a.kind === b.kind && a.canonicalName === b.canonicalName && a.text === b.text && a.path === b.path && a.ecosystem === b.ecosystem;

/**
 * The rows a link to a use opens: the project and the instances on its first chain expanded, and the row that is selected. A use
 * no direct package reaches is shown in its group, or at the top level of a lockfile without direct packages; a requirement in
 * its project.
 */
export function revealed(
  use: Pick<BrowserDependencyUse, 'row' | 'project' | 'chains' | 'directness'>,
): { expanded: string[]; selected: string } | undefined {
  if (!use.row || !use.project) return undefined;
  const project = projectKey(use.project.kind, use.project.path);
  if (use.row.kind !== 'Package' || (withoutDirectPackages(use.project) && use.chains.length === 0))
    return { expanded: [project], selected: childKey(project, rowSegment(use.row)) };
  const chain = use.chains[0];
  if (!chain) {
    const group = childKey(project, groupSegment(directnessGroup(use.directness)));
    return { expanded: [project, group], selected: childKey(group, rowSegment(use.row)) };
  }
  let key = project;
  const expanded = [project];
  for (const step of chain.steps) {
    key = childKey(key, rowSegment(step));
    expanded.push(key);
  }
  return { expanded: expanded.slice(0, -1), selected: key };
}

/**
 * The tree a filter shows: under each parent key, the rows on the matches' paths and the matches, in the order the matches list
 * them, each once; every parent is expanded.
 */
export function filteredTree(matches: BrowserDependencyMatch[]) {
  const children = new Map<string, BrowserDependencyTreeRow[]>();
  const seen = new Set<string>();
  const add = (parent: string, row: BrowserDependencyTreeRow, segment = rowSegment(row)) => {
    const key = childKey(parent, segment);
    if (!seen.has(key)) {
      seen.add(key);
      children.set(parent, [...(children.get(parent) ?? []), row]);
    }
    return key;
  };
  const projects: string[] = [];
  for (const match of matches) {
    const project = projectKey(match.project, match.projectPath);
    if (!projects.includes(project)) projects.push(project);
    let parent = match.group ? childKey(project, groupSegment(match.group)) : project;
    if (match.group && !children.has(parent)) children.set(parent, []);
    for (const row of match.path) parent = add(parent, row);
    add(parent, match.row);
  }
  return { projects, children };
}

const scopeTags: Partial<Record<BrowserDependencyKind, string>> = { Dev: 'Dev', Optional: 'Optional', Peer: 'Peer', Build: 'Build' };
const sourceTags: Partial<Record<BrowserDependencySourceKind, string>> = { Git: 'Git', Oci: 'OCI', Url: 'URL', Local: 'Local' };
/**
 * Tags for a scope other than runtime and a source other than a registry. A GitHub Actions reference is always a build-time git
 * source, so it gets neither tag.
 */
export const rowTags = (row: Pick<BrowserDependencyTreeRow, 'scope' | 'sourceKind'> & { ecosystem?: BrowserDependencyEcosystem }) =>
  [
    row.scope && !(row.ecosystem === 'GithubActions' && row.scope === 'Build') && scopeTags[row.scope],
    row.sourceKind && !(row.ecosystem === 'GithubActions' && row.sourceKind === 'Git') && sourceTags[row.sourceKind],
  ].filter((tag): tag is string => !!tag);

const count = (value: number | string, one: string, many: string) =>
  `${Number(value).toLocaleString('en-US')} ${Number(value) === 1 ? one : many}`;
export const plural = count;

/** A path relative to a project's directory. */
export const relativePath = (path: string, directory: string) =>
  directory && path.startsWith(directory + '/') ? path.slice(directory.length + 1) : path;

/** The project's name: its published package or directory, the repository at the root, and "GitHub workflows" for workflows. */
export const projectName = (project: Pick<BrowserDependencyProject, 'kind' | 'name'>, repository: string) =>
  project.kind === 'Workflows' ? 'GitHub workflows' : project.name || repository;

/**
 * Where a project is beside its name: its directory (none at the repository root), and why a manifest alone has no installed
 * versions ("no lockfile, versions not resolved"), unless its ecosystem has no lockfile format.
 * Its files are listed in its title and preview.
 */
export function projectPlace(project: BrowserDependencyProject) {
  if (project.kind === 'Workflows') return project.directory || '.github/workflows';
  const reason = project.kind === 'Manifest' && project.declaredReason ? declaredReasons[project.declaredReason] : undefined;
  return [project.directory, reason && `${reason}, versions not resolved`].filter(Boolean).join(' · ');
}

/** The project's files relative to its directory. */
export const projectFiles = (project: BrowserDependencyProject) =>
  project.files.map((file) => relativePath(file.path, project.directory)).join(' + ');

/** The project's counts: direct and total packages, or declarations, actions or images. */
export function projectCounts(project: BrowserDependencyProject) {
  if (project.kind === 'Workflows') return count(project.total, 'action', 'actions');
  if (Number(project.total) === 0) return 'No dependencies';
  if (project.kind === 'Manifest')
    return project.ecosystem === 'Docker'
      ? count(project.total, 'image', 'images')
      : `${Number(project.total).toLocaleString('en-US')} declared`;
  if (withoutDirectPackages(project) && Number(project.direct) === 0)
    return `${count(project.total, 'package', 'packages')} · direct dependencies not recorded`;
  return `${Number(project.direct).toLocaleString('en-US')} direct · ${Number(project.total).toLocaleString('en-US')} total`;
}

/** The repository's security analysis when it is not current: rows without findings say so in place of a clean statement. */
export const analysisText: Partial<Record<BrowserSecurityState, string>> = {
  Pending: 'Analysis pending',
  Failed: 'Analysis failed',
  Disabled: 'Analysis disabled',
  NotIndexed: 'Not analyzed',
};

/** The line above a dependency table about the rows that show no findings, for an analysis that checked packages; none otherwise. */
export function analysisNote(state?: BrowserSecurityState | null) {
  if (state === 'Scanned' || state === 'ActionsOnly') return 'Packages without a note have no known vulnerabilities.';
  if (state === 'Pending') return 'Findings are from the last analysis. A new one is running.';
  return undefined;
}

type Checkable = {
  ecosystem: BrowserDependencyEcosystem;
  referenceKind?: BrowserDependencyReferenceKind | null;
  sourceKind?: BrowserDependencySourceKind | null;
};

/** A short label for the findings cell and a sentence for the preview: why advisories are not matched against a row. */
export function notChecked(check: Exclude<BrowserAdvisoryCheck, 'Checked'>, row: Checkable): { label: string; reason: string } {
  const unresolved = 'Version not resolved';
  switch (check) {
    case 'UnsupportedEcosystem':
      return { label: 'No advisory data', reason: `Corfedo has no advisories for ${ecosystemNames[row.ecosystem]} packages.` };
    case 'OtherRegistry':
      return { label: 'Other registry', reason: 'Advisories cover the default registry, not this one.' };
    case 'GitOrUrlSource':
      return {
        label: row.sourceKind === 'Url' ? 'URL source' : 'Git source',
        reason: 'Advisories list registry releases, so a git or URL source can’t be matched.',
      };
    case 'CommitOrDigestPin':
      return {
        label: row.referenceKind === 'Digest' ? 'Pinned to a digest' : 'Pinned to a commit',
        reason: 'Advisories list release versions, so a commit or digest pin can’t be matched.',
      };
    case 'SymbolicReference':
      return { label: 'No fixed version', reason: 'It names a branch or tag that can move, not a release.' };
    case 'NoVersion':
      return { label: 'No version', reason: 'The file doesn’t name a version.' };
    case 'DeclaredRange':
      return { label: unresolved, reason: 'No lockfile pins this range, so the installed version is unknown.' };
    case 'UnresolvedVersionProperty':
      return { label: unresolved, reason: 'The version comes from a property this repository doesn’t define.' };
    case 'CatalogAlias':
      return { label: unresolved, reason: 'The version comes from a version catalog that isn’t resolved.' };
    case 'ManagedOutsideCheckout':
      return { label: unresolved, reason: 'The version is managed outside this repository.' };
    case 'NotRecordedByLockfile':
      return { label: unresolved, reason: 'Its lockfile doesn’t record a version for it.' };
    case 'UnclassifiedConstraint':
      return { label: 'Version form not checked', reason: 'Corfedo can’t read this version form.' };
  }
}

export type FindingsStatus =
  | { kind: 'none' }
  | { kind: 'reason'; label: string; reason: string }
  | { kind: 'findings' }
  | { kind: 'partial'; label: string; reason: string }
  | { kind: 'state'; text: string }
  | { kind: 'clean' };

/**
 * What a row's findings cell says, in one order everywhere: why advisories are not matched against the row, its own findings
 * or a range that allows affected versions (from the last analysis while a new one runs), the analysis state when it is not
 * current, or clean. None without security read access.
 */
export function findingsStatus(
  row: Checkable & {
    security?: {
      check?: BrowserAdvisoryCheck | null;
      openFindings: number | string;
      uncertainFindings: number | string;
      partialOverlaps?: number | string;
    } | null;
  },
  state?: BrowserSecurityState | null,
): FindingsStatus {
  const security = row.security;
  if (!security?.check || !state) return { kind: 'none' };
  if (security.check !== 'Checked') return { kind: 'reason', ...notChecked(security.check, row) };
  if (Number(security.openFindings) + Number(security.uncertainFindings) > 0) return { kind: 'findings' };
  if (Number(security.partialOverlaps ?? 0) > 0) return { kind: 'partial', ...partlyAffected };
  const text = analysisText[state];
  return text ? { kind: 'state', text } : { kind: 'clean' };
}

/** How a workflow row's uses spread: over several files by count, otherwise its file and jobs. */
export function actionUses(row: Pick<BrowserDependencyTreeRow, 'uses' | 'files'>) {
  return Number(row.files) > 1 ? `${count(row.uses, 'use', 'uses')} in ${count(row.files, 'workflow', 'workflows')}` : undefined;
}

export const ecosystemLabel = (project: Pick<BrowserDependencyProject, 'ecosystem'>) => ecosystemNames[project.ecosystem];

/**
 * The contexts of its file a row is limited to: the workflow jobs of an action ("jobs build and lint"), the Dockerfile stages of an
 * image ("stage release"), or the lockfile target frameworks or configurations of a package ("only in net8.0"). Up to three names
 * are listed, then "and N more"; `full` lists every name.
 */
export function contextText(
  row: { ecosystem: BrowserDependencyTreeRow['ecosystem']; contexts: string[] },
  declared: boolean,
  full = false,
) {
  const contexts = row.contexts;
  if (contexts.length === 0) return undefined;
  const one = contexts.length === 1;
  const prefix =
    declared && row.ecosystem === 'GithubActions'
      ? one
        ? 'job'
        : 'jobs'
      : declared && row.ecosystem === 'Docker'
        ? one
          ? 'stage'
          : 'stages'
        : 'only in';
  const names = full
    ? contexts.join(', ')
    : one
      ? contexts[0]
      : contexts.length <= 3
        ? `${contexts.slice(0, -1).join(', ')} and ${contexts.at(-1)}`
        : `${contexts.slice(0, 3).join(', ')} and ${(contexts.length - 3).toLocaleString('en-US')} more`;
  return `${prefix} ${names}`;
}

/** A list row's uses with their files, in file order; the first stands for the row. */
export const rowUses = (row: BrowserRepositoryDependencyRow) =>
  row.files.flatMap((file) => file.uses.map((use) => ({ file, use }))) as {
    file: BrowserRepositoryDependencyFile;
    use: BrowserRepositoryDependencyUse;
  }[];

/** The contexts of a list row's uses in one file, in order; none when an installed use is in every context of its lockfile. */
export function fileContexts(row: Pick<BrowserRepositoryDependencyRow, 'origin'>, file: BrowserRepositoryDependencyFile) {
  if (row.origin === 'Installed' && file.uses.some((use) => use.contexts.length === 0)) return [];
  return [...new Set(file.uses.flatMap((use) => use.contexts))];
}

/** The text of a row's version column: an instance's version (a commit shortened), a constraint, an action ref or an image tag. */
export const versionText = (row: Pick<BrowserDependencyTreeRow, 'text' | 'referenceKind'>) =>
  row.referenceKind === 'Commit' || row.referenceKind === 'Digest' ? row.text.slice(0, 12) : row.text;

/**
 * How a use is used: a direct or transitive dependency by its shortest chain, by its directness when no chain reaches it, or a
 * declaration, workflow reference or image.
 */
export function useKind(use: Pick<BrowserDependencyUse, 'row' | 'chains' | 'directness'>) {
  const row = use.row;
  if (!row) return '';
  if (row.kind === 'Requirement')
    return row.ecosystem === 'GithubActions'
      ? 'Workflow reference'
      : row.ecosystem === 'Docker'
        ? 'Container image'
        : ['Declared', row.declaredReason && declaredReasons[row.declaredReason]].filter(Boolean).join(', ');
  if (use.chains.length === 0) return use.directness === 'Transitive' ? 'Transitive dependency, path not recorded' : 'Directness unknown';
  return use.chains[0].steps.length === 1 ? 'Direct dependency' : 'Transitive dependency';
}
