import { describe, expect, it } from 'vitest';
import { mentionAt, parseForgeLink, removeMention, withoutPasted } from './mentions';

describe('typed mentions', () => {
  it('finds an @ at the start or after whitespace, up to the caret', () => {
    expect(mentionAt('@', 1)).toEqual({ start: 0, query: '' });
    expect(mentionAt('look at @pric', 13)).toEqual({ start: 8, query: 'pric' });
    expect(mentionAt('look at\n@src/cl', 15)).toEqual({ start: 8, query: 'src/cl' });
    expect(mentionAt('look at @pricing core', 21)).toBeUndefined();
    expect(mentionAt('mail me@example.com', 19)).toBeUndefined();
    expect(mentionAt('look at @pricing', 10)).toEqual({ start: 8, query: 'p' });
    expect(mentionAt('@' + 'x'.repeat(300), 301)).toBeUndefined();
  });

  it('removes the @query the chip replaces', () => {
    expect(removeMention('look at @pric please', { start: 8, query: 'pric' })).toEqual({ text: 'look at  please', caret: 8 });
  });
});

describe('pasted forge links', () => {
  it('parses GitHub repository, directory and file links with line ranges', () => {
    expect(parseForgeLink('https://github.com/Acme/pricing-core')).toEqual({
      host: 'github.com',
      name: 'Acme/pricing-core',
      kind: 'repository',
    });
    expect(parseForgeLink('https://github.com/acme/pricing-core.git')).toMatchObject({ name: 'acme/pricing-core', kind: 'repository' });
    expect(parseForgeLink('https://github.com/acme/pricing-core/tree/main/src/rules')).toEqual({
      host: 'github.com',
      name: 'acme/pricing-core',
      kind: 'directory',
      ref: 'main',
      path: 'src/rules',
      lines: undefined,
    });
    expect(parseForgeLink('https://github.com/acme/pricing-core/blob/main/src/claims.rs#L10-L20')).toEqual({
      host: 'github.com',
      name: 'acme/pricing-core',
      kind: 'file',
      ref: 'main',
      path: 'src/claims.rs',
      lines: [10, 20],
    });
    expect(parseForgeLink('https://github.com/acme/pricing-core/blob/main/src/claims.rs#L7')).toMatchObject({
      kind: 'file',
      lines: [7, 7],
    });
    expect(parseForgeLink('https://github.com/acme/pricing-core/blob/main/src/claims.rs')).toMatchObject({
      kind: 'file',
      lines: undefined,
    });
    expect(parseForgeLink('https://github.com/acme/pricing-core/tree/main')).toMatchObject({ kind: 'repository', ref: 'main' });
  });

  it('parses GitLab, Gitea and Forgejo, Bitbucket Cloud and Azure DevOps links', () => {
    expect(parseForgeLink('https://gitlab.example.com:8443/group/sub/app/-/blob/v2/lib/a%20b.rb#L3-9')).toEqual({
      host: 'gitlab.example.com:8443',
      name: 'group/sub/app',
      kind: 'file',
      ref: 'v2',
      path: 'lib/a b.rb',
      lines: [3, 9],
    });
    expect(parseForgeLink('https://gitlab.com/group/app/-/tree/main/lib')).toMatchObject({
      name: 'group/app',
      kind: 'directory',
      path: 'lib',
    });
    expect(parseForgeLink('https://gitea.example.com/org/app/src/branch/main/cmd/main.go#L5-L8')).toMatchObject({
      name: 'org/app',
      kind: 'file',
      ref: 'main',
      path: 'cmd/main.go',
      lines: [5, 8],
    });
    expect(parseForgeLink('https://gitea.example.com/org/app/src/commit/1f3a9c2/cmd')).toMatchObject({
      kind: 'path',
      ref: '1f3a9c2',
      path: 'cmd',
    });
    expect(parseForgeLink('https://bitbucket.org/team/app/src/main/src/app.ts#lines-4:6')).toMatchObject({
      name: 'team/app',
      kind: 'file',
      ref: 'main',
      path: 'src/app.ts',
      lines: [4, 6],
    });
    expect(parseForgeLink('https://dev.azure.com/org/project/_git/repo?path=/src/app.cs&version=GBmain&line=12&lineEnd=14')).toEqual({
      host: 'dev.azure.com',
      name: 'org/project/repo',
      kind: 'file',
      ref: 'main',
      path: 'src/app.cs',
      lines: [12, 14],
    });
    expect(parseForgeLink('https://dev.azure.com/org/project/_git/repo')).toMatchObject({ name: 'org/project/repo', kind: 'repository' });
  });

  it('leaves other text and links alone', () => {
    for (const text of [
      'github.com/acme/pricing-core',
      'see https://github.com/acme/app',
      'https://github.com/acme',
      'ftp://github.com/acme/app',
      'https://user:secret@github.com/acme/app',
      'https://github.com/acme/app/../other',
      'https://example.com/?q=1',
      'https://github.com/acme/app#readme',
    ])
      expect(parseForgeLink(text)).toBeUndefined();
    expect(parseForgeLink('https://github.com/acme/app/blob/main/a.rs#L9-L3')).toMatchObject({ kind: 'file', lines: undefined });
  });

  it('removes the pasted link from the text it was pasted into', () => {
    const link = 'https://github.com/acme/app';
    expect(withoutPasted(`look at ${link} please`, link)).toBe('look at please');
    expect(withoutPasted(link, link)).toBe('');
    expect(withoutPasted('nothing here', link)).toBe('nothing here');
  });
});
