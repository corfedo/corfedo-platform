import { describe, expect, it } from 'vitest';
import type { BrowserAdvisoryMember, BrowserSecurityCoverageKind, BrowserSecurityFindingDetail } from '../../api/generated';
import {
  advisoryChoice,
  affectedText,
  cvssMetrics,
  describingMember,
  findingTimeline,
  findingToken,
  fileToken,
  entriesAffectedText,
  packageChoice,
  packageToken,
  parseFindingToken,
  parsePackageFilter,
  parsePackageToken,
  rangeText,
  unscoredReason,
  ecosystemNames,
  coverageGaps,
  declaredText,
  resolutionText,
  uncertainText,
} from './model';
import { decodePreview } from '../search/url';
import { findingFilter } from './findings/FindingsPage';
import { advisoriesSearch, findingsSearch } from './search';

const source = (osvId: string) => ({
  osvId,
  database: 'Ghsa' as const,
  licence: 'CcBy40' as const,
  recordUrl: `https://osv.dev/vulnerability/${osvId}`,
});
const member = (osvId: string, extra: Partial<BrowserAdvisoryMember> = {}): BrowserAdvisoryMember => ({
  source: source(osvId),
  modified: '2026-09-01T00:00:00Z',
  active: true,
  severity: 'High',
  cwes: [],
  references: [],
  vectors: [],
  ...extra,
});

describe('package and reference tokens', () => {
  it('splits a package token at the first dot and keeps scoped names whole', () => {
    expect(packageToken({ ecosystem: 'Npm', name: '@scope/a.b' })).toBe('npm.@scope/a.b');
    expect(parsePackageToken('npm.@scope/a.b')).toEqual({ ecosystem: 'Npm', name: '@scope/a.b' });
    expect(parsePackageToken('github-actions.actions/checkout')).toEqual({ ecosystem: 'GithubActions', name: 'actions/checkout' });
    expect(parsePackageToken('crates.serde')).toBeUndefined();
    expect(parsePackageFilter('maven/org.apache:log4j-core')).toEqual({ ecosystem: 'Maven', name: 'org.apache:log4j-core' });
  });

  it('keeps Pulumi package identities and display labels in dependency views', () => {
    const key = { ecosystem: 'Pulumi' as const, name: 'networking' };
    expect(packageToken(key)).toBe('pulumi.networking');
    expect(parsePackageToken(packageToken(key))).toEqual(key);
    expect(parsePackageFilter('pulumi/networking')).toEqual(key);
    expect(ecosystemNames.Pulumi).toBe('Pulumi');
    expect(packageChoice({ ecosystem: 'Pulumi', canonicalName: 'networking', displayName: 'networking' })).toEqual({
      value: 'pulumi/networking',
      label: 'networking (Pulumi)',
    });
  });

  it('round-trips the composite finding token and rejects malformed ones', () => {
    const token = findingToken({ repositoryId: '104', findingId: '9001' });
    expect(token).toMatch(/^finding\.[A-Za-z0-9_-]+$/);
    expect(parseFindingToken(token)).toEqual({ repositoryId: '104', findingId: '9001' });
    expect(parseFindingToken('finding.e30')).toBeUndefined();
    expect(parseFindingToken('finding:9001')).toBeUndefined();
  });
});

describe('affected ranges', () => {
  it('formats range events in reading form', () => {
    expect(
      rangeText({
        kind: 'Semver',
        events: [
          { kind: 'Introduced', value: '0' },
          { kind: 'Fixed', value: '4.17.21' },
        ],
      }),
    ).toBe('< 4.17.21');
    expect(
      rangeText({
        kind: 'Ecosystem',
        events: [
          { kind: 'Introduced', value: '2.0.0' },
          { kind: 'Fixed', value: '2.15.0' },
        ],
      }),
    ).toBe('>= 2.0.0, < 2.15.0');
    expect(
      rangeText({
        kind: 'Semver',
        events: [
          { kind: 'Introduced', value: '2.4.1' },
          { kind: 'LastAffected', value: '2.4.1' },
        ],
      }),
    ).toBe('2.4.1 only');
    expect(
      rangeText({
        kind: 'Semver',
        events: [
          { kind: 'Introduced', value: '1.0.0' },
          { kind: 'Fixed', value: '1.2.0' },
          { kind: 'Introduced', value: '2.0.0' },
        ],
      }),
    ).toBe('>= 1.0.0, < 1.2.0; >= 2.0.0');
    expect(rangeText({ kind: 'Git', events: [{ kind: 'Introduced', value: 'abc' }] })).toBe('commit range');
    expect(affectedText([], ['1.0.0', '1.0.1'])).toBe('1.0.0, 1.0.1');
  });

  it('previews a repository file at its commit only when the code is readable', () => {
    const commit = 'a'.repeat(40);
    expect(decodePreview(fileToken('12', 'web/package.json', commit, true))).toEqual({
      kind: 'source',
      repositoryId: '12',
      path: 'web/package.json',
      commit,
    });
    expect(decodePreview(fileToken('12', 'Cargo.lock', undefined, true))).toEqual({
      kind: 'source',
      repositoryId: '12',
      path: 'Cargo.lock',
    });
    expect(fileToken('12', 'web/package.json', commit, false)).toBeUndefined();
  });

  it('states each matched interval once', () => {
    const range = (...bounds: [string, string][]) => ({
      kind: 'Ecosystem' as const,
      events: bounds.flatMap(([introduced, fixed]) => [
        { kind: 'Introduced' as const, value: introduced },
        { kind: 'Fixed' as const, value: fixed },
      ]),
    });
    expect(entriesAffectedText([{ ranges: [range(['4.2', '4.2.15'])] }, { ranges: [range(['5.0', '5.0.8'], ['4.2', '4.2.15'])] }])).toBe(
      '>= 4.2, < 4.2.15; >= 5.0, < 5.0.8',
    );
    expect(entriesAffectedText([{ ranges: [], versions: ['1.0.0', '1.0.1'] }, { ranges: [range(['1.1', '1.2'])] }])).toBe(
      '1.0.0; 1.0.1; >= 1.1, < 1.2',
    );
  });
});

describe('advisory facts', () => {
  it('names CVSS 3.x base metrics and leaves other vectors as text', () => {
    const parsed = cvssMetrics('CVSS:3.1/AV:N/AC:L/PR:H/UI:N/S:U/C:H/I:H/A:H')!;
    expect(parsed.version).toBe('3.1');
    expect(parsed.metrics.slice(0, 3)).toEqual([
      { label: 'Attack vector', value: 'Network' },
      { label: 'Attack complexity', value: 'Low' },
      { label: 'Privileges required', value: 'High' },
    ]);
    expect(cvssMetrics('CVSS:4.0/AV:N/AC:L/AT:N/PR:N/UI:N/VC:H/VI:H/VA:H/SC:N/SI:N/SA:N')).toBeUndefined();
  });

  it('names the vector version an unscored severity comes from', () => {
    expect(unscoredReason({ members: [member('GHSA-1', { vectors: [{ type: 'CVSS_V4', score: 'CVSS:4.0/AV:N' }] })] })).toBe(
      'CVSS v4 not calculated',
    );
    expect(unscoredReason({ members: [member('GHSA-1')] })).toBeUndefined();
  });

  it('describes the advisory with the title source, else the first active member', () => {
    const members = [member('PYSEC-1', { active: false }), member('GHSA-1'), member('GHSA-2')];
    const heading = { groupId: '1', advisoryId: 'GHSA-1', severity: 'High' as const, classification: 'Vulnerability' as const };
    expect(describingMember({ advisory: { ...heading, titleSource: source('GHSA-2') }, members })?.source.osvId).toBe('GHSA-2');
    expect(describingMember({ advisory: heading, members })?.source.osvId).toBe('GHSA-1');
  });
});

describe('finding timeline', () => {
  it('orders publication, update, detection, dismissal and resolution, naming a departed actor', () => {
    const detail = {
      finding: { firstDetectedAt: '2026-09-20T08:00:00Z', manifestPath: 'package-lock.json' },
      advisoryModified: '2026-09-28T00:00:00Z',
      dismissal: { reason: 'NotUsed', dismissedAt: '2026-09-24T00:00:00Z' },
      resolvedAt: '2026-10-01T00:00:00Z',
    } as BrowserSecurityFindingDetail;
    const entries = findingTimeline(detail, { members: [member('GHSA-1', { published: '2021-05-06T00:00:00Z' })] });
    expect(entries.map((entry) => entry.kind)).toEqual(['published', 'detected', 'dismissed', 'updated', 'resolved']);
    expect(entries[2]).toMatchObject({ reason: 'not used', actor: 'a former member' });
    expect(entries[4].resolution).toBeUndefined();
    expect(findingTimeline({ ...detail, resolution: 'Recheck' }).at(-1)).toMatchObject({ kind: 'resolved', resolution: 'Recheck' });
    expect(
      findingTimeline(
        { ...detail, advisoryModified: '2021-05-06T00:00:00Z' },
        { members: [member('GHSA-1', { published: '2021-05-06T00:00:00Z' })] },
      ).some((entry) => entry.kind === 'updated'),
    ).toBe(false);
  });
});

describe('resolution text', () => {
  it('names what resolved the finding and does not claim a code change for a re-check or an advisory change', () => {
    expect(resolutionText('Build')).toBe('Resolved: the latest indexed code no longer uses an affected version');
    expect(resolutionText('Recheck')).toBe('Resolved: a new check of the indexed code found no affected version');
    expect(resolutionText('AdvisoryChanged')).toBe('Resolved: the updated advisory no longer covers this version');
    expect(resolutionText('AdvisoryWithdrawn')).toBe('Resolved: the advisory was withdrawn');
    expect(resolutionText(null)).toBe('Resolved');
  });
});

describe('findings queue URL', () => {
  it('maps URL filters to the Web API filter with the package carrying its ecosystem', () => {
    const search = findingsSearch({
      q: '  lod  ',
      state: 'open,uncertain',
      severity: 'unknown,high',
      classification: 'malware',
      ecosystem: 'pypi',
      package: 'npm/@scope/name',
      sort: 'newest',
      cursor: 'abc',
    });
    expect(search.q).toBe('lod');
    expect(findingFilter(search)).toEqual({
      q: 'lod',
      state: ['Open', 'Uncertain'],
      severity: ['Unknown', 'NotCalculated', 'High'],
      classification: ['Malware'],
      repositoryId: undefined,
      ecosystem: 'Npm',
      package: '@scope/name',
      advisory: undefined,
      sort: 'Newest',
      cursor: 'abc',
    });
    expect(findingsSearch({ q: 'ab' }).q).toBeUndefined();
    expect(findingFilter(findingsSearch({ state: 'all' })).state).toBeUndefined();
    expect(findingFilter(findingsSearch({})).state).toEqual(['Open']);
  });

  it('offers completions as filter values that the queue URL accepts', () => {
    const pkg = packageChoice({ ecosystem: 'Npm', canonicalName: '@scope/name', displayName: '@Scope/Name' });
    expect(pkg).toEqual({ value: 'npm/@scope/name', label: '@Scope/Name (npm)' });
    expect(findingsSearch({ package: pkg.value }).package).toBe('npm/@scope/name');
    expect(advisoryChoice({ displayId: 'CVE-2019-10744', matchedToken: 'GHSA-jf85-cpcp-j695' })).toEqual({
      value: 'CVE-2019-10744',
      label: 'CVE-2019-10744 (GHSA-jf85-cpcp-j695)',
    });
    expect(advisoryChoice({ displayId: 'CVE-2019-10744' }).label).toBe('CVE-2019-10744');
  });

  it('keeps a decimal repository ID', () => {
    expect(findingsSearch({ repository: '12' }).repository).toBe('12');
    expect(findingsSearch({ repository: '012' }).repository).toBeUndefined();
    expect(findingsSearch({ repository: '0' }).repository).toBeUndefined();
  });

  it('keeps an opaque advisory cursor', () => {
    expect(advisoriesSearch({ cursor: 'c2VjdXJpdHktYWR2aXNvcmllcwo' }).cursor).toBe('c2VjdXJpdHktYWR2aXNvcmllcwo');
    expect(advisoriesSearch({ cursor: 'a b' }).cursor).toBeUndefined();
  });
});

describe('coverageGaps', () => {
  it('lists what was not checked per ecosystem and leaves evaluated subjects out', () => {
    expect(
      coverageGaps([
        { ecosystem: 'Nuget', kind: 'EvaluatedSubjects', count: 3 },
        { ecosystem: 'Nuget', kind: 'ManifestsWithoutLockfile', count: 22 },
        { ecosystem: 'Nuget', kind: 'DeclaredRangesNotEvaluated', count: 86 },
        { ecosystem: 'Nuget', kind: 'DeclaredRangeManifests', count: 17 },
        { ecosystem: 'Maven', kind: 'EvaluatedSubjects', count: 40 },
        { ecosystem: 'Maven', kind: 'UnresolvedVersionProperty', count: 2 },
        { ecosystem: 'Packagist', kind: 'UnsupportedPackages', count: 43 },
        { ecosystem: 'Packagist', kind: 'UnsupportedDeclared', count: 1 },
        { ecosystem: 'Packagist', kind: 'UnsupportedFiles', count: 2 },
        { ecosystem: 'GithubActions', kind: 'EvaluatedSubjects', count: 5 },
        { ecosystem: 'GithubActions', kind: 'CommitOrDigestPin', count: '1' },
        { ecosystem: 'Npm', kind: 'PartlyAffectedRanges', count: 3, category: 'NotResolved' },
      ]),
    ).toEqual([
      { ecosystem: 'Nuget', text: '86 declared versions in 17 files not checked · 22 manifests without a lockfile' },
      { ecosystem: 'Maven', text: '2 versions set by properties the repository does not define' },
      {
        ecosystem: 'Packagist',
        text: 'vulnerability matching not supported, 43 packages and 1 declared dependency in 2 files not checked',
      },
      { ecosystem: 'GithubActions', text: '1 dependency pinned to a commit or digest' },
      { ecosystem: 'Npm', text: '3 ranges that allow affected versions' },
    ]);
  });

  it('is empty when everything found was checked', () => {
    expect(coverageGaps([{ ecosystem: 'Npm', kind: 'EvaluatedSubjects', count: 12 }])).toEqual([]);
  });

  it('words engine gaps by kind and a kind without its own text by its category', () => {
    expect(
      coverageGaps([
        { ecosystem: 'Gradle', kind: 'CatalogAlias', count: 4, category: 'NotResolved' },
        { ecosystem: 'Maven', kind: 'ManagedOutsideCheckout', count: 1, category: 'NotResolved' },
        { ecosystem: 'Rubygems', kind: 'UnclassifiedConstraint', count: 5, category: 'GrammarNotEvaluated' },
        { ecosystem: 'Hex', kind: 'NewKind' as BrowserSecurityCoverageKind, count: 2, category: 'NotResolved' },
      ]),
    ).toEqual([
      { ecosystem: 'Gradle', text: '4 versions from a version catalog' },
      { ecosystem: 'Maven', text: '1 version managed outside the repository' },
      { ecosystem: 'Rubygems', text: '5 versions in a form that is not checked' },
      { ecosystem: 'Hex', text: '2 dependencies whose version is not known' },
    ]);
  });
});

describe('declarations', () => {
  it('explain an affected declared version and the other uncertain reasons', () => {
    expect(uncertainText('DeclaredVersion', '1.2.3')).toBe('Declared version 1.2.3 is affected. Check the version your build uses.');
    expect(uncertainText('MovingTag', 'v4')).toBe('Moving tag, so the resolved release is not recorded');
    expect(uncertainText('ConditionalRange', '>=1.0,<2')).toBe(
      'Every version >=1.0,<2 allows is affected, but the declaration applies only under a condition.',
    );
    expect(declaredText).toBe('Version not resolved');
  });
});
