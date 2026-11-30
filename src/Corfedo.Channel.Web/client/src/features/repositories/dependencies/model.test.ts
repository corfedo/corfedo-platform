import { describe, expect, it } from 'vitest';
import type {
  BrowserDeclaredReason,
  BrowserDependencyMatch,
  BrowserDependencyProject,
  BrowserDependencyTreeRow,
} from '../../../api/generated';
import {
  actionUses,
  analysisNote,
  ancestorKeys,
  childKey,
  contextText,
  directnessGroup,
  fileContexts,
  filteredTree,
  findingsStatus,
  groupSegment,
  keyParts,
  projectCounts,
  projectFiles,
  projectKey,
  projectPlace,
  revealed,
  rowSegment,
  rowTags,
  rowUses,
  samePackage,
  treeGroups,
  useKind,
  versionText,
  withoutDirectPackages,
} from './model';

const row = (name: string, ordinal: number, extra: Partial<BrowserDependencyTreeRow> = {}): BrowserDependencyTreeRow => ({
  kind: 'Package',
  ecosystem: 'Npm',
  name,
  canonicalName: name,
  text: '1.0.0',
  path: 'package-lock.json',
  ordinal,
  requirements: 0,
  cycle: false,
  contexts: [],
  uses: 1,
  files: 1,
  ...extra,
});
const project = (extra: Partial<BrowserDependencyProject> = {}): BrowserDependencyProject => ({
  kind: 'Locked',
  path: 'web/package-lock.json',
  ecosystem: 'Npm',
  name: 'web',
  directory: 'web',
  files: [
    { path: 'web/package.json', kind: 'Manifest' },
    { path: 'web/package-lock.json', kind: 'Lockfile' },
  ],
  direct: 3,
  total: 12,
  directPackages: 3,
  pathNotRecorded: 0,
  directnessUnknown: 0,
  ...extra,
});

describe('dependency tree keys', () => {
  it('keys a row by its path, so one package under two parents has two keys', () => {
    const top = projectKey('Locked', 'Cargo.lock');
    const viaA = childKey(childKey(top, rowSegment(row('a', 7))), rowSegment(row('shared', 9)));
    const viaB = childKey(childKey(top, rowSegment(row('b', 8))), rowSegment(row('shared', 9)));
    expect(viaA).not.toBe(viaB);
    expect(keyParts(viaA)).toEqual({ project: top, instances: [7, 9], depth: 2 });
    expect(ancestorKeys(viaA)).toEqual([top, childKey(top, 'i:7')]);
    expect(rowSegment(row('a', 3, { kind: 'Requirement' }))).toBe('r:3');
    expect(groupSegment('PathNotRecorded')).toBe('g:PathNotRecorded');
    expect(keyParts(childKey(childKey(top, groupSegment('DirectnessUnknown')), 'i:3'))).toEqual({ project: top, instances: [3], depth: 2 });
  });

  it('tints rows of the same package version in the same file only', () => {
    expect(samePackage(row('a', 1), row('a', 2))).toBe(true);
    expect(samePackage(row('a', 1), row('a', 2, { text: '2.0.0' }))).toBe(false);
    expect(samePackage(row('a', 1), row('a', 2, { path: 'other/package-lock.json' }))).toBe(false);
    expect(samePackage(row('a', 1), row('a', 1, { kind: 'Requirement' }))).toBe(false);
  });
});

describe('arrival reveal', () => {
  it('expands the project and the instances above the use, and selects it', () => {
    const top = projectKey('Locked', 'Cargo.lock');
    const use = {
      project: project({ path: 'Cargo.lock' }),
      row: row('h11', 9),
      chains: [{ steps: [row('openai', 2), row('httpx', 5), row('h11', 9)], contexts: [] }],
    };
    expect(revealed(use)).toEqual({
      expanded: [top, childKey(top, 'i:2'), childKey(childKey(top, 'i:2'), 'i:5')],
      selected: childKey(childKey(childKey(top, 'i:2'), 'i:5'), 'i:9'),
    });
  });

  it('places a direct dependency at the project level, an unreached one in its group and a declaration in its project', () => {
    const top = projectKey('Locked', 'web/package-lock.json');
    expect(revealed({ project: project(), row: row('a', 1), chains: [{ steps: [row('a', 1)], contexts: [] }] })).toEqual({
      expanded: [top],
      selected: childKey(top, 'i:1'),
    });
    const unknown = childKey(top, 'g:DirectnessUnknown');
    expect(revealed({ project: project(), row: row('a', 1), chains: [] })).toEqual({
      expanded: [top, unknown],
      selected: childKey(unknown, 'i:1'),
    });
    const transitive = childKey(top, 'g:PathNotRecorded');
    expect(revealed({ project: project(), row: row('a', 1), chains: [], directness: 'Transitive' })).toEqual({
      expanded: [top, transitive],
      selected: childKey(transitive, 'i:1'),
    });
    expect(revealed({ project: project({ direct: 0, directPackages: 0 }), row: row('a', 1), chains: [], directness: 'Unknown' })).toEqual({
      expanded: [top],
      selected: childKey(top, 'i:1'),
    });
    const manifest = project({ kind: 'Manifest', path: 'docs/requirements.txt' });
    expect(revealed({ project: manifest, row: row('jinja2', 3, { kind: 'Requirement', text: '==3.1.3' }), chains: [] })).toEqual({
      expanded: [projectKey('Manifest', 'docs/requirements.txt')],
      selected: childKey(projectKey('Manifest', 'docs/requirements.txt'), 'r:3'),
    });
    expect(revealed({ project: null, row: null, chains: [] })).toBeUndefined();
  });
});

describe('unreached groups', () => {
  it('groups a package no direct package reaches by its directness, with each group counted on the project', () => {
    expect(directnessGroup('Transitive')).toBe('PathNotRecorded');
    expect(directnessGroup('Unknown')).toBe('DirectnessUnknown');
    expect(directnessGroup(undefined)).toBe('DirectnessUnknown');
    expect(treeGroups.map((x) => [x.group, x.label, x.count(project({ pathNotRecorded: 150, directnessUnknown: 6 }))])).toEqual([
      ['PathNotRecorded', 'Transitive, path not recorded', 150],
      ['DirectnessUnknown', 'Directness unknown', 6],
    ]);
    expect(withoutDirectPackages(project({ directPackages: 0 }))).toBe(true);
    expect(withoutDirectPackages(project())).toBe(false);
    expect(withoutDirectPackages(project({ kind: 'Manifest', directPackages: 0 }))).toBe(false);
  });
});

describe('filtered tree', () => {
  it('lists each row once under its parent, in match order, with the groups of the packages no direct package reaches', () => {
    const matches: BrowserDependencyMatch[] = [
      { project: 'Locked', projectPath: 'package-lock.json', path: [row('a', 1)], row: row('x', 3) },
      { project: 'Locked', projectPath: 'package-lock.json', path: [row('a', 1)], row: row('y', 4) },
      { project: 'Locked', projectPath: 'package-lock.json', path: [], row: row('z', 6), group: 'DirectnessUnknown' },
      { project: 'Locked', projectPath: 'package-lock.json', path: [], row: row('w', 7), group: 'PathNotRecorded' },
      {
        project: 'Workflows',
        projectPath: null,
        path: [],
        row: row('actions/checkout', 0, { kind: 'Requirement', ecosystem: 'GithubActions', text: 'v4' }),
      },
    ];
    const { projects, children } = filteredTree(matches);
    const top = projectKey('Locked', 'package-lock.json');
    expect(projects).toEqual([top, projectKey('Workflows')]);
    expect(children.get(top)?.map((item) => item.name)).toEqual(['a']);
    expect(children.get(childKey(top, 'i:1'))?.map((item) => item.name)).toEqual(['x', 'y']);
    expect(children.get(childKey(top, 'g:DirectnessUnknown'))?.map((item) => item.name)).toEqual(['z']);
    expect(children.get(childKey(top, 'g:PathNotRecorded'))?.map((item) => item.name)).toEqual(['w']);
    expect(children.get(projectKey('Workflows'))?.map((item) => item.name)).toEqual(['actions/checkout']);
  });
});

describe('labels', () => {
  it('names tags, versions and how a use is used', () => {
    expect(rowTags({ scope: 'Dev', sourceKind: 'Oci' })).toEqual(['Dev', 'OCI']);
    expect(rowTags({ scope: 'Runtime', sourceKind: 'Registry' })).toEqual([]);
    expect(rowTags({ scope: 'Build', sourceKind: 'Git', ecosystem: 'GithubActions' })).toEqual([]);
    expect(rowTags({ scope: 'Build', sourceKind: 'Oci', ecosystem: 'GithubActions' })).toEqual(['OCI']);
    expect(versionText({ text: 'a'.repeat(40), referenceKind: 'Commit' })).toBe('a'.repeat(12));
    expect(useKind({ row: row('a', 1), chains: [{ steps: [row('a', 1)], contexts: [] }] })).toBe('Direct dependency');
    expect(useKind({ row: row('a', 1), chains: [{ steps: [row('b', 2), row('a', 1)], contexts: [] }] })).toBe('Transitive dependency');
    expect(useKind({ row: row('a', 1), chains: [] })).toBe('Directness unknown');
    expect(useKind({ row: row('a', 1), chains: [], directness: 'Unknown' })).toBe('Directness unknown');
    expect(useKind({ row: row('a', 1), chains: [], directness: 'Transitive' })).toBe('Transitive dependency, path not recorded');
    expect(useKind({ row: row('actions/checkout', 1, { kind: 'Requirement', ecosystem: 'GithubActions' }), chains: [] })).toBe(
      'Workflow reference',
    );
    expect(useKind({ row: row('a', 1, { kind: 'Requirement', declaredReason: 'NotMatchedToLockfile' }), chains: [] })).toBe(
      'Declared, not matched to a lockfile',
    );
    expect(useKind({ row: row('a', 1, { kind: 'Requirement', ecosystem: 'Go', declaredReason: 'NoLockfileFormat' }), chains: [] })).toBe(
      'Declared',
    );
  });

  it('describes a project by its directory and counts, with its files relative to its directory', () => {
    expect(projectFiles(project())).toBe('package.json + package-lock.json');
    expect(projectPlace(project())).toBe('web');
    expect(projectCounts(project({ withFindings: 2 }))).toBe('3 direct · 12 total');
    expect(projectCounts(project({ direct: 0, total: 0 }))).toBe('No dependencies');
    expect(projectCounts(project({ direct: 0, directPackages: 0, total: 40 }))).toBe('40 packages · direct dependencies not recorded');
    expect(projectCounts(project({ kind: 'Lockfile', direct: 0, directPackages: 0, total: 1 }))).toBe(
      '1 package · direct dependencies not recorded',
    );
    expect(projectCounts(project({ direct: 2, directPackages: 0, total: 40 }))).toBe('2 direct · 40 total');
    const manifest = (declaredReason: BrowserDeclaredReason) =>
      project({
        kind: 'Manifest',
        path: 'docs/requirements.txt',
        directory: 'docs',
        ecosystem: 'Pypi',
        declaredReason,
        files: [{ path: 'docs/requirements.txt', kind: 'Manifest' }],
      });
    expect(projectPlace(manifest('NoLockfile'))).toBe('docs · no lockfile, versions not resolved');
    expect(projectPlace(manifest('NotMatchedToLockfile'))).toBe('docs · not matched to a lockfile, versions not resolved');
    expect(projectPlace(manifest('NoLockfileFormat'))).toBe('docs');
    expect(projectCounts(project({ kind: 'Manifest', total: 4 }))).toBe('4 declared');
    expect(projectCounts(project({ kind: 'Workflows', total: 1 }))).toBe('1 action');
    expect(projectPlace(project({ kind: 'Locked', directory: '' }))).toBe('');
  });

  it('spreads a workflow row over its workflows only when they are several', () => {
    expect(actionUses(row('actions/checkout', 1, { uses: 7, files: 4 }))).toBe('7 uses in 4 workflows');
    expect(actionUses(row('actions/checkout', 1, { uses: 3, files: 1 }))).toBeUndefined();
  });

  it('names the contexts a row is limited to, up to three and then how many more', () => {
    expect(contextText({ ecosystem: 'GithubActions', contexts: ['build'] }, true)).toBe('job build');
    expect(contextText({ ecosystem: 'GithubActions', contexts: ['build', 'lint', 'test'] }, true)).toBe('jobs build, lint and test');
    expect(contextText({ ecosystem: 'GithubActions', contexts: ['build', 'lint', 'test', 'docs', 'e2e'] }, true)).toBe(
      'jobs build, lint, test and 2 more',
    );
    expect(contextText({ ecosystem: 'GithubActions', contexts: ['build', 'lint', 'test', 'docs', 'e2e'] }, true, true)).toBe(
      'jobs build, lint, test, docs, e2e',
    );
    expect(contextText({ ecosystem: 'Docker', contexts: ['0', 'release'] }, true)).toBe('stages 0 and release');
    expect(contextText({ ecosystem: 'Nuget', contexts: ['.NETStandard,Version=v2.0'] }, false)).toBe('only in .NETStandard,Version=v2.0');
    expect(contextText({ ecosystem: 'Nuget', contexts: ['net6.0', 'net7.0', 'net8.0', 'net9.0'] }, false)).toBe(
      'only in net6.0, net7.0, net8.0 and 1 more',
    );
    expect(contextText({ ecosystem: 'Npm', contexts: [] }, false)).toBeUndefined();
  });

  it("lists a row's uses by file and the contexts of the uses in one file", () => {
    const ci = {
      path: 'ci.yml',
      kind: 'Manifest' as const,
      uses: [
        { location: '12', ordinal: 0, contexts: ['build'] },
        { location: '30', ordinal: 1, contexts: ['lint'] },
      ],
    };
    const release = { path: 'release.yml', kind: 'Manifest' as const, uses: [{ location: '18', ordinal: 0, contexts: ['publish'] }] };
    expect(rowUses({ files: [ci, release] } as never).map((x) => `${x.file.path}:${x.use.location}`)).toEqual([
      'ci.yml:12',
      'ci.yml:30',
      'release.yml:18',
    ]);
    expect(fileContexts({ origin: 'Action' }, ci)).toEqual(['build', 'lint']);
    const lock = {
      path: 'packages.lock.json',
      kind: 'Lockfile' as const,
      uses: [
        { ordinal: 0, contexts: ['net8.0'] },
        { ordinal: 1, contexts: [] },
      ],
    };
    expect(fileContexts({ origin: 'Installed' }, lock)).toEqual([]);
    expect(fileContexts({ origin: 'Installed' }, { ...lock, uses: [lock.uses[0]] })).toEqual(['net8.0']);
  });
});

describe('findings status', () => {
  const security = (extra: object = {}) => ({
    check: 'Checked' as const,
    openFindings: 0,
    uncertainFindings: 0,
    below: 0,
    partialOverlaps: 0,
    ...extra,
  });

  it('names why a row is not checked before findings, the analysis state and clean', () => {
    const pinned = row('actions/checkout', 1, {
      kind: 'Requirement',
      ecosystem: 'GithubActions',
      referenceKind: 'Commit',
      security: security({ check: 'CommitOrDigestPin' }),
    });
    expect(findingsStatus(pinned, 'Pending')).toEqual({
      kind: 'reason',
      label: 'Pinned to a commit',
      reason: 'Advisories list release versions, so a commit or digest pin can’t be matched.',
    });
    expect(findingsStatus(row('a', 1, { security: security({ openFindings: 1 }) }), 'Pending')).toEqual({ kind: 'findings' });
    expect(findingsStatus(row('a', 1, { security: security({ openFindings: 1, partialOverlaps: 2 }) }), 'Scanned')).toEqual({
      kind: 'findings',
    });
    expect(findingsStatus(row('a', 1, { security: security({ partialOverlaps: 2 }) }), 'Pending')).toEqual({
      kind: 'partial',
      label: 'Range allows affected versions',
      reason: 'Some versions this range allows have known vulnerabilities.',
    });
    expect(findingsStatus(row('a', 1, { security: security() }), 'Pending')).toEqual({ kind: 'state', text: 'Analysis pending' });
    expect(findingsStatus(row('a', 1, { security: security() }), 'Scanned')).toEqual({ kind: 'clean' });
    expect(findingsStatus(row('a', 1, { security: security({ check: null }) }), 'Scanned')).toEqual({ kind: 'none' });
    expect(findingsStatus(row('a', 1), 'Scanned')).toEqual({ kind: 'none' });
  });

  it('labels each reason for its row', () => {
    expect(
      findingsStatus(row('serde', 1, { ecosystem: 'Swift', security: security({ check: 'UnsupportedEcosystem' }) }), 'Scanned'),
    ).toMatchObject({ label: 'No advisory data', reason: 'Corfedo has no advisories for Swift packages.' });
    expect(findingsStatus(row('a', 1, { sourceKind: 'Url', security: security({ check: 'GitOrUrlSource' }) }), 'Scanned')).toMatchObject({
      label: 'URL source',
    });
    expect(
      findingsStatus(row('a', 1, { referenceKind: 'Digest', security: security({ check: 'CommitOrDigestPin' }) }), 'Scanned'),
    ).toMatchObject({ label: 'Pinned to a digest' });
    expect(
      findingsStatus(row('react', 1, { kind: 'Requirement', security: security({ check: 'DeclaredRange' }) }), 'Scanned'),
    ).toMatchObject({ label: 'Version not resolved', reason: 'No lockfile pins this range, so the installed version is unknown.' });
  });

  it('says what a quiet row means only for an analysis that checked packages', () => {
    expect(analysisNote('Scanned')).toBe('Packages without a note have no known vulnerabilities.');
    expect(analysisNote('Pending')).toBe('Findings are from the last analysis. A new one is running.');
    expect(analysisNote('Failed')).toBeUndefined();
    expect(analysisNote('NotChecked')).toBeUndefined();
  });
});
