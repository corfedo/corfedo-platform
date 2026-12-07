import { describe, expect, it } from 'vitest';
import type { BrowserDiscoveryRule, BrowserSyncRun } from '../../api/generated';
import { credential, kindInfo, kinds, missingField, originInput, originMessages } from './kinds';
import { intervalLabel, listLines, progress, runState, scheduleLine, selection } from './model';
import { instructions, option, optionIds, sourceOptions } from './options';

const rule: BrowserDiscoveryRule = {
  ruleId: 'r',
  revision: '3',
  forgeConnectionId: 'c',
  name: 'All',
  includeArchived: false,
  enabled: true,
  include: [],
  exclude: [],
  indexAutomatically: false,
  neverIndexedRepositories: 0,
};
const run = (status: BrowserSyncRun['status'], extra: Partial<BrowserSyncRun> = {}): BrowserSyncRun => ({
  runId: 'run',
  kind: 'Discovery',
  forgeConnectionId: 'c',
  ruleId: 'r',
  trigger: 'Manual',
  status,
  startedAt: '2026-10-16T10:00:00Z',
  repositoriesSeen: 0,
  repositoriesSelected: 0,
  repositoriesAdded: 0,
  repositoriesNoLongerMatched: 0,
  repositoriesUnavailable: 0,
  repositoriesChecked: 0,
  repositoriesToCheck: 0,
  repositoriesChanged: 0,
  buildsRequested: 0,
  repositoriesFailed: 0,
  ...extra,
});

describe('credentials', () => {
  it('sets exactly the member of the kind, trims names and tokens and keeps the private key as entered', () => {
    for (const info of kinds) {
      const values = Object.fromEntries(info.fields.map((field) => [field.name, ` ${field.name} `]));
      const built = credential(info.kind, values);
      expect(Object.values(built).filter(Boolean)).toHaveLength(1);
      expect(missingField(info.kind, values)).toBeUndefined();
    }
    expect(credential('GiteaToken', { username: ' alice ', token: ' t0k ' })).toEqual({ giteaToken: { username: 'alice', token: 't0k' } });
    expect(credential('GerritToken', { username: ' robot ', token: ' a/b+c ' })).toEqual({
      gerritToken: { username: 'robot', token: 'a/b+c' },
    });
    expect(credential('GitHubApp', { appId: '1', installationId: '2', privateKeyPem: 'KEY\n' }).gitHubApp?.privateKeyPem).toBe('KEY\n');
    expect(missingField('AzureDevOpsToken', { organization: 'acme', token: '  ' })?.name).toBe('token');
  });
});

describe('setup options', () => {
  it('have unique ids and each uses a provider its credential kind serves', () => {
    expect(new Set(optionIds).size).toBe(sourceOptions.length);
    for (const item of sourceOptions) expect(kindInfo(item.kind).providers, item.id).toContain(item.provider);
  });

  const values = { web: 'https://corfedo.test', slug: 'acme', fields: {} };
  const links = (id: Parameters<typeof option>[0], extra: Partial<typeof values> & { origin?: string } = {}) =>
    instructions(option(id), { ...values, ...extra }).flatMap((step) => (step.link ? [step.link.href] : []));

  it('link to the cloud service until a server URL is valid, then to that server', () => {
    expect(links('gitlab')[0]).toBe(
      'https://gitlab.com/-/user_settings/personal_access_tokens?name=Corfedo&scopes=read_api%2Cread_repository',
    );
    expect(links('gitlab', { origin: 'https://git.example.com/' })[0]).toMatch(/^https:\/\/git\.example\.com\/-\/user_settings\//);
    expect(links('github-app')[0]).toBe(
      'https://github.com/settings/apps/new?name=Corfedo+acme&url=https%3A%2F%2Fcorfedo.test&public=false' +
        '&webhook_active=false&contents=read',
    );
    expect(links('github-token')).toEqual([
      'https://github.com/settings/personal-access-tokens/new?name=Corfedo&description=Corfedo+acme&contents=read',
      'https://github.com/settings/tokens/new',
    ]);
    expect(links('github-token', { origin: 'https://github.example.com' })).toEqual([
      'https://github.example.com/settings/personal-access-tokens/new',
      'https://github.example.com/settings/tokens/new',
    ]);
  });

  it('wait for the server URL of Gitea, Forgejo and Gerrit, the workspace of Bitbucket and the organization of Azure DevOps', () => {
    expect(links('gerrit')).toEqual([]);
    expect(links('gerrit', { origin: 'https://gerrit.example.com/' })).toEqual(['https://gerrit.example.com/settings/#HTTPCredentials']);
    for (const id of ['gitea', 'forgejo'] as const) {
      expect(links(id)).toEqual([]);
      expect(instructions(option(id), values)[0].missing).toBe('Enter the server URL to get links to its settings pages.');
      expect(links(id, { origin: 'https://codeberg.org' })).toEqual(['https://codeberg.org/user/settings/applications']);
    }
    expect(links('bitbucket-cloud')).toEqual(['https://id.atlassian.com/manage-profile/security/api-tokens']);
    expect(links('bitbucket-cloud', { fields: { workspace: ' acme ' } })[0]).toBe(
      'https://bitbucket.org/acme/workspace/settings/access-tokens',
    );
    expect(links('bitbucket-cloud', { fields: { workspace: 'a/b' } })).toHaveLength(1);
    expect(links('azure-devops')).toEqual([]);
    expect(links('azure-devops', { fields: { organization: 'acme' } })).toEqual(['https://dev.azure.com/acme/_usersSettings/tokens']);
  });
});

describe('origins', () => {
  it('offers the cloud service, an optional self-hosted server or a required server URL per kind', () => {
    expect(kinds.map((info) => [info.kind, info.origin.mode])).toEqual([
      ['GitHubApp', 'optional'],
      ['GitHubToken', 'optional'],
      ['GitLabToken', 'optional'],
      ['GiteaToken', 'required'],
      ['BitbucketCloudToken', 'saas'],
      ['AzureDevOpsToken', 'saas'],
      ['GerritToken', 'required'],
    ]);
    expect(kindInfo('GitLabToken').origin).toMatchObject({ cloud: 'https://gitlab.com', selfHosted: 'GitLab self-managed' });
  });

  it('accepts https server addresses and names obvious mistakes', () => {
    expect(originInput(' https://git.example.com/ ')).toEqual({ origin: 'https://git.example.com/' });
    expect(originInput('https://git.example.com:8443')).toEqual({ origin: 'https://git.example.com:8443' });
    expect(originInput('  ')).toEqual({ error: originMessages.missing });
    for (const text of [
      'http://git.example.com',
      'git.example.com',
      'https://git.example.com/gitea',
      'https://git.example.com/./',
      'https://git.example.com?',
      'https://user@git.example.com',
    ])
      expect(originInput(text), text).toEqual({ error: originMessages.form });
    for (const text of [
      'https://10.0.0.1',
      'https://[::1]',
      'https://2130706433',
      'https://0x7f.1',
      'https://localhost:8443',
      'https://git.localhost',
      'https://git.example.com.',
    ])
      expect(originInput(text), text).toEqual({ error: originMessages.host });
  });
});

describe('rules', () => {
  it('reads pasted lists without blank lines and describes selections', () => {
    expect(listLines(' acme/a \r\n\n  \nhttps://github.com/acme/b\n')).toEqual(['acme/a', 'https://github.com/acme/b']);
    expect(selection(rule)).toBe('All accessible repositories');
    expect(selection({ ...rule, owner: 'acme' })).toBe('Owner acme');
    expect(selection({ ...rule, listedRepositories: 1 })).toBe('List of 1 repository');
    expect(selection({ ...rule, owner: 'acme', include: ['acme/api-*'] })).toBe('Owner acme · 1 pattern');
    expect(selection({ ...rule, include: ['*/api-*'], exclude: ['*-archive', 'legacy/*'] })).toBe(
      'All accessible repositories · 3 patterns',
    );
  });

  it('tells waiting, stopped and failed runs apart', () => {
    expect(runState(run('Completed'))).toBe('completed');
    expect(runState(run('LimitReached'))).toBe('limit');
    expect(runState(run('Cancelled', { failureCategory: 'CredentialRejected' }))).toBe('failed');
    expect(runState(run('Cancelled'))).toBe('cancelled');
    expect(runState(run('Active', { failureCategory: 'Unreachable' }))).toBe('waiting');
    expect(runState(run('Active', { waitingUntil: '2026-10-16T12:20:00Z' }))).toBe('waiting');
    expect(runState(run('Active'))).toBe('active');
  });

  it('describes progress per kind and the wait for a rate limit', () => {
    expect(progress(run('Active', { repositoriesSeen: 214, repositoriesAdded: 12 }))).toBe('214 seen · 12 added');
    const check = run('Active', {
      kind: 'ChangeCheck',
      repositoriesChecked: 120,
      repositoriesToCheck: 340,
      waitingUntil: '2026-10-16T14:20:00',
    });
    expect(progress(check)).toBe('120 of 340 checked · Waiting for rate limit until 2:20 PM');
    // A check counts its repositories with its first batch.
    expect(progress(run('Active', { kind: 'ChangeCheck' }))).toBe('Starting');
    expect(progress(run('Active', { kind: 'ChangeCheck', waitingUntil: '2026-10-16T14:20:00' }))).toBe(
      'Starting · Waiting for rate limit until 2:20 PM',
    );
  });
});

describe('sync schedules', () => {
  it('names intervals and says when a schedule runs next', () => {
    expect([15, 60, 360, 1440, null].map(intervalLabel)).toEqual([
      'Every 15 minutes',
      'Every hour',
      'Every 6 hours',
      'Every day',
      'Manual only',
    ]);
    const now = Date.parse('2026-10-16T10:00:00Z');
    expect(scheduleLine('Checked for changes 4 min ago', '2026-10-16T10:11:00Z', 15, now)).toBe(
      'Checked for changes 4 min ago · next in 11 min.',
    );
    expect(scheduleLine('No discovery yet', '2026-10-16T09:00:00Z', 360, now)).toBe('No discovery yet · next soon');
    expect(scheduleLine('No discovery yet', null, 360, now)).toBe('No discovery yet · next soon');
    expect(scheduleLine('No discovery yet', null, null, now)).toBe('No discovery yet · Manual only');
  });
});
