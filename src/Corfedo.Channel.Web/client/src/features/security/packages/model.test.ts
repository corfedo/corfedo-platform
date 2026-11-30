import { describe, expect, it } from 'vitest';
import type { BrowserPackageAffectingAdvisory, BrowserPackageUsageVersion, BrowserPackageVersionFindings } from '../../../api/generated';
import { affectedVersionsText, affecting, upgradeText, useParts, useText, usesSummary, usesSummaryParts, versionEntries } from './model';

const version = (origin: BrowserPackageUsageVersion['origin'], text: string, subject = text): BrowserPackageUsageVersion => ({
  origin,
  text,
  subject,
  repositories: 1,
  direct: 0,
  transitive: 1,
  unknown: 0,
  instances: 1,
  sourceKinds: [],
});
const advisory = (id: string, severity: 'High' | 'Critical') => ({
  advisory: { groupId: id, advisoryId: id, severity, classification: 'Vulnerability' as const },
  fixedVersions: ['0.16.0'],
  open: 1,
  uncertain: 0,
  dismissed: 0,
});

describe('package page', () => {
  it('orders affected versions first by severity, then newest first, then declared and workflow groups', () => {
    const findings = [
      {
        origin: 'Installed',
        subject: '0.14.0',
        open: 1,
        uncertain: 0,
        dismissed: 0,
        resolved: 0,
        repositories: 1,
        upgradePending: false,
        advisories: [advisory('GHSA-a', 'High'), advisory('GHSA-b', 'Critical')],
        upgrade: { candidate: '0.16.0', addressedFindings: 2, openFindings: 2, remainingAdvisories: 0 },
      },
      {
        origin: 'Installed',
        subject: '0.9.1',
        open: 1,
        uncertain: 0,
        dismissed: 0,
        resolved: 0,
        repositories: 1,
        upgradePending: true,
        advisories: [advisory('GHSA-a', 'High')],
      },
    ] as unknown as BrowserPackageVersionFindings[];
    const entries = versionEntries(
      [
        version('Declared', '==0.14.0', '0.14.0'),
        version('Installed', '0.9.1'),
        version('Installed', '0.14.0'),
        version('Installed', '0.16.0'),
        version('Installed', '0.15.0'),
      ],
      findings,
    );
    expect(entries.map((entry) => [entry.heading, entry.version.text, entry.severity, upgradeText(entry)])).toEqual([
      [undefined, '0.14.0', 'Critical', '0.16.0'],
      [undefined, '0.9.1', 'High', 'Not checked yet'],
      [undefined, '0.16.0', undefined, undefined],
      [undefined, '0.15.0', undefined, undefined],
      ['Declared versions', '==0.14.0', undefined, undefined],
    ]);
  });

  it('narrows affecting advisories to a version by subject and origin', () => {
    const row = (id: string, ...versions: [BrowserPackageAffectingAdvisory['versions'][number]['origin'], string][]) =>
      ({
        advisory: { groupId: id, advisoryId: id, severity: 'High', classification: 'Vulnerability' },
        versions: versions.map(([origin, subject]) => ({ origin, subject })),
        repositories: 1,
        open: 1,
        uncertain: 0,
        dismissed: 0,
      }) as BrowserPackageAffectingAdvisory;
    const rows = [
      row('GHSA-a', ['Installed', '1.0.0'], ['Installed', '1.1.0'], ['Declared', '1.0.0']),
      row('GHSA-b', ['Declared', '1.0.0']),
    ];
    expect(affecting(rows).map((item) => item.advisory.advisoryId)).toEqual(['GHSA-a', 'GHSA-b']);
    expect(affecting(rows, version('Installed', '1.0.0')).map((item) => item.advisory.advisoryId)).toEqual(['GHSA-a']);
    expect(affecting(rows, version('Declared', '==1.0.0', '1.0.0')).map((item) => item.advisory.advisoryId)).toEqual(['GHSA-a', 'GHSA-b']);
    expect(affectedVersionsText(rows[0].versions)).toBe('1.0.0 +2');
    expect(affectedVersionsText(rows[1].versions)).toBe('1.0.0');
  });

  it('says how a repository uses the package', () => {
    expect(useText({ origin: 'Installed', directness: 'Transitive', via: ['openai', 'httpx'], path: 'py/uv.lock' })).toBe(
      'Transitive via openai → httpx · uv.lock',
    );
    expect(useText({ origin: 'Installed', directness: 'Direct', via: [], path: 'uv.lock' })).toBe('Direct · uv.lock');
    expect(
      useText({ origin: 'Declared', directness: 'Direct', via: [], path: 'scripts/requirements.txt', declaredReason: 'NoLockfile' }),
    ).toBe('Declared in scripts/requirements.txt · no lockfile');
    expect(
      useText({
        origin: 'Declared',
        directness: 'Direct',
        via: [],
        path: 'packages/template/package.json',
        declaredReason: 'NotMatchedToLockfile',
      }),
    ).toBe('Declared in packages/template/package.json · not matched to a lockfile');
    expect(useText({ origin: 'Declared', directness: 'Direct', via: [], path: 'yarn.lock', declaredReason: 'NotResolved' })).toBe(
      'Declared in yarn.lock · not resolved in the lockfile',
    );
    expect(useText({ origin: 'Declared', directness: 'Direct', via: [], path: 'go.mod', declaredReason: 'NoLockfileFormat' })).toBe(
      'Declared in go.mod',
    );
    expect(
      usesSummary([
        { origin: 'Installed', directness: 'Direct', path: 'a/uv.lock' },
        { origin: 'Installed', directness: 'Transitive', path: 'b/uv.lock' },
      ]),
    ).toBe('2 files · direct, transitive');
    expect(
      usesSummary([
        { origin: 'Installed', directness: 'Transitive', path: 'uv.lock' },
        { origin: 'Installed', directness: 'Transitive', path: 'uv.lock' },
      ]),
    ).toBe('2 uses · transitive · uv.lock');
  });

  it('splits a use text so the file it names can stay visible', () => {
    expect(useParts({ origin: 'Installed', directness: 'Unknown', via: [], path: 'app/composer.lock' })).toEqual({
      lead: 'Directness unknown',
      tail: ' · composer.lock',
    });
    expect(useParts({ origin: 'Installed', directness: 'Transitive', via: [], path: 'docs/Pipfile.lock' })).toEqual({
      lead: 'Transitive',
      tail: ' · Pipfile.lock',
    });
    expect(
      usesSummaryParts([
        { origin: 'Installed', directness: 'Unknown', path: 'mix.lock' },
        { origin: 'Installed', directness: 'Direct', path: 'mix.lock' },
      ]),
    ).toEqual({ lead: '2 uses · directness unknown, direct', tail: ' · mix.lock' });
    expect(useParts({ origin: 'Installed', directness: 'Transitive', via: ['openai', 'httpx'], path: 'py/uv.lock' })).toEqual({
      lead: 'Transitive via openai → httpx',
      tail: ' · uv.lock',
    });
    expect(
      useParts({ origin: 'Declared', directness: 'Direct', via: [], path: 'scripts/requirements.txt', declaredReason: 'NoLockfile' }),
    ).toEqual({ lead: 'Declared in', tail: ' scripts/requirements.txt · no lockfile' });
    expect(useParts({ origin: 'Action', directness: 'Direct', via: [], path: '.github/workflows/ci.yml' })).toEqual({
      lead: 'Used in .github/workflows/ci.yml',
    });
    expect(
      usesSummaryParts([
        { origin: 'Installed', directness: 'Transitive', path: 'uv.lock' },
        { origin: 'Installed', directness: 'Direct', path: 'uv.lock' },
      ]),
    ).toEqual({ lead: '2 uses · transitive, direct', tail: ' · uv.lock' });
    expect(
      usesSummaryParts([
        { origin: 'Installed', directness: 'Direct', path: 'a/uv.lock' },
        { origin: 'Installed', directness: 'Direct', path: 'b/uv.lock' },
      ]),
    ).toEqual({ lead: '2 files · direct' });
  });
});
