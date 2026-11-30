import { describe, expect, it } from 'vitest';
import { previewToken } from '../search/url';
import { dependencyToken, findingToken, parseDependencyToken, type UseKey } from './model';
import { dependenciesSearch, findingsSearch, packageSearch, packagesSearch, securityPreview } from './search';

describe('security page previews', () => {
  it('accepts findings, advisories and source files', () => {
    const finding = findingToken({ repositoryId: '14', findingId: '168' });
    const source = previewToken({ kind: 'source', repositoryId: '14', path: 'package.json', commit: 'a'.repeat(40) });
    expect(securityPreview(finding)).toBe(finding);
    expect(securityPreview('advisory.GHSA-2v46-p5h4-248w')).toBe('advisory.GHSA-2v46-p5h4-248w');
    expect(securityPreview(source)).toBe(source);
    expect(findingsSearch({ preview: source }).preview).toBe(source);
  });

  it('drops directories, other kinds and malformed tokens', () => {
    expect(securityPreview(previewToken({ kind: 'directory', repositoryId: '14', path: 'src' }))).toBeUndefined();
    expect(securityPreview('repository.14')).toBeUndefined();
    expect(securityPreview('finding.not-json')).toBeUndefined();
    expect(securityPreview('advisory.<script>')).toBeUndefined();
    expect(securityPreview(42)).toBeUndefined();
  });
});

describe('findings filters', () => {
  it('keeps a version only with its package and an upgrade only with its version', () => {
    const exact = findingsSearch({ package: 'npm/lodash', version: '1.0.0', upgrade: '1.1.0' });
    expect([exact.package, exact.version, exact.upgrade]).toEqual(['npm/lodash', '1.0.0', '1.1.0']);
    expect(findingsSearch({ version: '1.0.0', upgrade: '1.1.0' })).toMatchObject({ version: undefined, upgrade: undefined });
    expect(findingsSearch({ package: 'npm/lodash', upgrade: '1.1.0' })).toMatchObject({ version: undefined, upgrade: undefined });
  });
});

describe('dependencies tab', () => {
  const use: UseKey = {
    repositoryId: '14',
    path: '.github/workflows/ci.yml',
    ecosystem: 'GithubActions',
    name: 'actions/checkout',
    origin: 'Action',
    text: 'v4',
    location: undefined,
  };

  it('round-trips a use through its dependency token, keeping an ordinal only with its revision', () => {
    const token = dependencyToken(use);
    expect(token).toMatch(/^dependency\.[A-Za-z0-9_-]+$/);
    expect(parseDependencyToken(token)).toEqual(use);
    expect(dependenciesSearch({ preview: token }).preview).toBe(token);
    const installed = {
      ...use,
      ecosystem: 'Npm' as const,
      name: '@scope/a',
      origin: 'Installed' as const,
      text: '1.2.3',
      path: 'web/package-lock.json',
    };
    expect(parseDependencyToken(dependencyToken({ ...installed, location: 'node_modules/@scope/a', ordinal: 0, revision: 'r1' }))).toEqual({
      ...installed,
      location: 'node_modules/@scope/a',
      ordinal: 0,
      revision: 'r1',
    });
    expect(parseDependencyToken(dependencyToken({ ...installed, ordinal: 4 }))).toEqual(installed);
  });

  it('accepts Pulumi filters and declared previews with subdirectory manifests', () => {
    const pulumi: UseKey = {
      repositoryId: '14',
      path: 'components/PulumiPlugin.json',
      ecosystem: 'Pulumi',
      name: 'shared',
      origin: 'Declared',
      text: 'v2.0.0',
      location: undefined,
    };
    const preview = dependencyToken(pulumi);
    expect(parseDependencyToken(preview)).toEqual(pulumi);
    expect(dependenciesSearch({ ecosystem: 'pulumi', preview })).toMatchObject({ ecosystem: 'pulumi', preview });
  });

  it('rejects dependency tokens with unknown values', () => {
    const encode = (value: object) =>
      `dependency.${btoa(JSON.stringify(value)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')}`;
    const valid = { r: '14', p: 'package-lock.json', e: 'npm', n: 'chalk', o: 'Installed', t: '5.6.1' };
    expect(parseDependencyToken(encode(valid))).toMatchObject({ ecosystem: 'Npm', name: 'chalk' });
    expect(parseDependencyToken(encode({ ...valid, e: 'unknown' }))).toBeUndefined();
    expect(parseDependencyToken(encode({ ...valid, o: 'Vendored' }))).toBeUndefined();
    expect(parseDependencyToken(encode({ ...valid, r: '0' }))).toBeUndefined();
    expect(parseDependencyToken(encode({ ...valid, p: '' }))).toBeUndefined();
    expect(parseDependencyToken(encode({ ...valid, i: -1, v: 'r1' }))).not.toHaveProperty('ordinal');
    expect(parseDependencyToken('dependency.not-json')).toBeUndefined();
    expect(securityPreview(`package.${encode(valid).slice(11)}`)).toBeUndefined();
  });

  it('keeps known filter values and drops the rest', () => {
    expect(
      dependenciesSearch({ view: 'packages', all: '1', q: '  lodash ', ecosystem: 'npm', vulnerable: '1', cursor: 'abc_-1.2' }),
    ).toEqual({ view: 'packages', all: '1', q: 'lodash', ecosystem: 'npm', vulnerable: '1', cursor: 'abc_-1.2', preview: undefined });
    expect(dependenciesSearch({ view: 'graph', all: 'yes', q: '   ', ecosystem: 'cobol', vulnerable: 'yes', cursor: 'a/b' })).toEqual({
      view: undefined,
      all: undefined,
      q: undefined,
      ecosystem: undefined,
      vulnerable: undefined,
      cursor: undefined,
      preview: undefined,
    });
  });
});

describe('packages', () => {
  it('keeps the directory filters and a package page version', () => {
    expect(packagesSearch({ q: ' lo ', ecosystem: 'npm', findings: '1', cursor: 'x.1' })).toEqual({
      q: 'lo',
      ecosystem: 'npm',
      findings: '1',
      cursor: 'x.1',
    });
    expect(packagesSearch({ ecosystem: 'cobol', findings: 'yes' })).toEqual({
      q: undefined,
      ecosystem: undefined,
      findings: undefined,
      cursor: undefined,
    });
    expect(packageSearch({ version: '==3.1.3', cursor: 'x.50' })).toEqual({ version: '==3.1.3', cursor: 'x.50' });
  });
});
