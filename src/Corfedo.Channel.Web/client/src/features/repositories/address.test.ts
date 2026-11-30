import { describe, expect, it } from 'vitest';
import { internalPath, publicPath, repositoryParam, repositoryRewrite } from './address';

describe('repository addresses', () => {
  it('name a repository by owner/name, its canonical name when that starts with digits, and its ID when a segment is a dash', () => {
    expect(repositoryParam({ repositoryId: '7', name: 'github.com/acme/api' })).toBe('acme/api');
    expect(repositoryParam({ repositoryId: '7', name: 'gitlab.com/acme/platform/web' })).toBe('platform/web');
    expect(repositoryParam({ repositoryId: '7', name: 'git.example.com:8443/api' })).toBe('git.example.com:8443/api');
    expect(repositoryParam({ repositoryId: '7', name: 'github.com/1234/api' })).toBe('github.com/1234/api');
    expect(repositoryParam({ repositoryId: '7', name: 'github.com/acme/-' })).toBe('7');
  });

  it('read the name up to the dash segment and the tab after it', () => {
    expect(internalPath('/repositories/acme/api')).toBe('/repositories/acme%2Fapi');
    expect(internalPath('/repositories/acme/api/')).toBe('/repositories/acme%2Fapi');
    expect(internalPath('/repositories/acme/api/-/code/src/-/main.rs')).toBe('/repositories/acme%2Fapi/code/src/-/main.rs');
    expect(internalPath('/repositories/github.com/acme/api/-/security')).toBe('/repositories/github.com%2Facme%2Fapi/security');
    expect(internalPath('/repositories/dev.azure.com/org/My%20Project/app/-/dependencies')).toBe(
      '/repositories/dev.azure.com%2Forg%2FMy%20Project%2Fapp/dependencies',
    );
  });

  it('read an ID permalink as one segment, with or without the dash', () => {
    expect(internalPath('/repositories/42')).toBe('/repositories/42');
    expect(internalPath('/repositories/42/-/code/src')).toBe('/repositories/42/code/src');
    expect(internalPath('/repositories/42/code/src')).toBe('/repositories/42/code/src');
  });

  it('leave other paths alone', () => {
    expect(internalPath('/repositories')).toBe('/repositories');
    expect(internalPath('/settings/repositories/42/access')).toBe('/settings/repositories/42/access');
    expect(publicPath('/security/findings/4/9')).toBe('/security/findings/4/9');
    expect(repositoryRewrite.input({ url: new URL('https://corfedo.test/repositories?q=api') })).toBeUndefined();
  });

  it('write the name segments, then the dash and the tab', () => {
    expect(publicPath('/repositories/acme%2Fapi')).toBe('/repositories/acme/api');
    expect(publicPath('/repositories/acme%2Fapi/')).toBe('/repositories/acme/api');
    expect(publicPath('/repositories/acme%2Fapi/code/src/main.rs')).toBe('/repositories/acme/api/-/code/src/main.rs');
    expect(publicPath('/repositories/acme%2Fapi/code/')).toBe('/repositories/acme/api/-/code');
    expect(publicPath('/repositories/git.example.com%3A8443%2Fapi/security')).toBe('/repositories/git.example.com:8443/api/-/security');
    expect(publicPath('/repositories/42/processing')).toBe('/repositories/42/-/processing');
  });

  it('round-trip through the router rewrite with the query and hash kept', () => {
    const shown = new URL('https://corfedo.test/repositories/acme/api/-/code/src/a%20b.rs?lines=3#top');
    const internal = new URL(repositoryRewrite.input({ url: shown })!);
    expect(internal.pathname).toBe('/repositories/acme%2Fapi/code/src/a%20b.rs');
    expect(new URL(repositoryRewrite.output({ url: internal })!).href).toBe(shown.href);
  });
});
