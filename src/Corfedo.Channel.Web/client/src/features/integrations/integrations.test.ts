import { describe, expect, it } from 'vitest';
import type {
  BrowserIntegrationProfile,
  BrowserIntegrationQuestionReason,
  BrowserIntegrationQuestionStatus,
  BrowserIntegrationSummary,
  BrowserQuestionHealth,
  BrowserSlackAppSummary,
} from '../../api/generated';
import {
  addableApps,
  appNextStep,
  bindingFailure,
  bindingStatusLabels,
  channelOptions,
  checkFailure,
  checkOutcome,
  consentCallback,
  failureReason,
  installationState,
  installCallback,
  integrationAttention,
  installFailure,
  joinNames,
  matchChannels,
  noChannels,
  noMessages,
  profileWarning,
  questionDetail,
  questionReasonLabels,
  questionSourceLabels,
  questionStatus,
  readyToAddLabel,
  removeConsequence,
  replyReasonLabels,
  requestNextStep,
  setupStep,
  tokenFailure,
  unconnectedApps,
} from './integrations';
import { providers } from './providers';
import { teamsSetupText } from './providers/teams';

const { Slack: slack, Teams: teams } = providers;

const profile = (change: Partial<BrowserIntegrationProfile> = {}): BrowserIntegrationProfile => ({
  profileId: 'p',
  name: 'Support',
  deleted: false,
  restrictedToGroups: false,
  groups: [],
  ...change,
});

describe('profile warning', () => {
  it('names the case where the profile limits who gets answers', () => {
    expect(profileWarning(profile())).toBeUndefined();
    expect(profileWarning(profile({ restrictedToGroups: true, groups: ['Support', 'Platform', 'Sales'] }))).toBe(
      'Only members of Support, Platform and Sales get answers.',
    );
    expect(profileWarning(profile({ restrictedToGroups: true, groups: ['Support'] }))).toBe('Only members of Support get answers.');
    expect(profileWarning(profile({ restrictedToGroups: true }))).toBe(
      'No group can use this profile, so only administrators get answers.',
    );
    // Deletion outweighs the groups it was restricted to.
    expect(profileWarning(profile({ deleted: true, restrictedToGroups: true, groups: ['Support'] }))).toBe(
      'This profile was deleted. Choose another. Until then, Corfedo can’t answer.',
    );
    expect(profileWarning(null)).toBe('No profile is chosen. Until one is, Corfedo can’t answer.');
  });

  it('writes no semicolons', () => {
    for (const value of [profile({ deleted: true }), profile({ restrictedToGroups: true }), null])
      expect(profileWarning(value)).not.toContain(';');
  });
});

describe('installation state', () => {
  const summary = (change: Partial<BrowserIntegrationSummary>): BrowserIntegrationSummary => ({
    installationId: 'i',
    provider: 'Slack',
    externalWorkspaceId: 'T1',
    externalWorkspaceName: 'Acme',
    status: 'Active',
    installedAt: '2026-10-25T00:00:00Z',
    revision: '1',
    missingScopes: [],
    app: { appId: 'a', name: 'Corfedo', own: true, disabled: false },
    ...change,
  });
  const disabled = { appId: 'a', name: 'Corfedo', own: true, disabled: true };

  it('shows out-of-date permissions in place of Active only', () => {
    expect(installationState(summary({})).label).toBe('Active');
    expect(installationState(summary({ missingScopes: ['channels:read'] })).label).toBe('Permissions out of date');
    expect(installationState(summary({ status: 'Suspended', missingScopes: ['channels:read'] })).label).toBe('Suspended');
  });

  it('shows one state: removed, suspended, app disabled, needs reconnecting, then out-of-date permissions', () => {
    expect(installationState(summary({ status: 'Uninstalled', app: disabled })).label).toBe('Removed');
    expect(installationState(summary({ status: 'Suspended', app: disabled })).label).toBe('Suspended');
    expect(installationState(summary({ status: 'ReauthorizationRequired', app: disabled })).label).toBe('App disabled');
    expect(installationState(summary({ app: disabled, missingScopes: ['channels:read'] })).label).toBe('App disabled');
    expect(installationState(summary({ status: 'ReauthorizationRequired', missingScopes: ['channels:read'] })).label).toBe(
      'Needs reconnecting',
    );
  });

  const failed = {
    inboundId: 'q',
    receivedAt: '2026-10-25T10:00:00Z',
    source: 'DirectMessage',
    status: 'NotAnswered',
    reason: 'RunFailed',
    attempts: 0,
  } as const;

  it('shows an active integration that does not answer, then one that waits for its first message', () => {
    expect(installationState(summary({ health: { awaitingFirstRequest: false } })).label).toBe('Active');
    expect(installationState(summary({ health: { awaitingFirstRequest: true } })).label).toBe('Waiting for first message');
    expect(installationState(summary({ health: { awaitingFirstRequest: false, unanswered: failed } })).label).toBe('Not answering');
    expect(
      installationState(summary({ missingScopes: ['channels:read'], health: { awaitingFirstRequest: false, unanswered: failed } })).label,
    ).toBe('Permissions out of date');
  });

  it('names what needs an administrator and leaves their own choices out', () => {
    expect(integrationAttention(summary({}))).toBeUndefined();
    expect(integrationAttention(summary({ health: { awaitingFirstRequest: true } }))).toBeUndefined();
    expect(integrationAttention(summary({ status: 'ReauthorizationRequired' }))).toBe('needs reconnecting.');
    expect(integrationAttention(summary({ missingScopes: ['channels:read'] }))).toBe('has permissions out of date.');
    expect(integrationAttention(summary({ health: { awaitingFirstRequest: false, unanswered: failed } }))).toBe(
      'did not answer recent questions.',
    );
    for (const change of [
      { status: 'Suspended' },
      { status: 'Uninstalled' },
      { app: disabled, status: 'ReauthorizationRequired' },
    ] satisfies Partial<BrowserIntegrationSummary>[])
      expect(integrationAttention(summary(change))).toBeUndefined();
  });

  it('invites a test message when nothing arrived, in the provider’s chat and by the app’s name', () => {
    expect(noMessages(summary({}), slack.chat)).toBe('Nothing in the last 30 days. Message Corfedo in Slack to check that it answers.');
    expect(noMessages(summary({ app: { appId: 'a', name: 'Acme Assistant', own: true, disabled: false } }), teams.chat)).toBe(
      'Nothing in the last 30 days. Message Acme Assistant in Teams to check that it answers.',
    );
  });

  it('invites no test message to an integration that cannot answer', () => {
    for (const change of [
      { status: 'Uninstalled' },
      { status: 'Suspended' },
      { status: 'ReauthorizationRequired' },
      { app: disabled },
    ] satisfies Partial<BrowserIntegrationSummary>[])
      expect(noMessages(summary(change), slack.chat)).toBe('Nothing in the last 30 days.');
  });
});

describe('channels', () => {
  it('match names containing the search text, ignoring case and a leading #', () => {
    const channels = [{ name: 'engineering' }, { name: 'general' }, { name: 'eng-ops' }];
    expect(matchChannels(channels, '#ENG')).toEqual([{ name: 'engineering' }, { name: 'eng-ops' }]);
    expect(matchChannels(channels, '  ')).toEqual(channels);
  });

  it('offer no channels, the chosen ones or every channel, with each provider’s lines', () => {
    expect(channelOptions(slack)).toEqual([
      { value: 'Off', title: 'No channels' },
      { value: 'Selected', title: 'Only the channels you choose', line: undefined },
      {
        value: 'All',
        title: 'Every channel the app is in',
        line: 'Including channels the app joins later. In Slack, add the app to a channel to answer there.',
      },
    ]);
    expect(channelOptions(teams).map((option) => option.line)).toEqual([
      undefined,
      'Group chats are not answered.',
      'Every team and group chat the app is in, now and later. To answer in a team, add the app to it in Teams.',
    ]);
  });

  it('say what to do while the app is in no channel, and only that nothing matches after a search', () => {
    expect(noChannels(teams, '')).toBe('The app sees no channel yet. To answer in a team, add the app to it in Teams.');
    expect(noChannels(slack, '')).toBe('The app sees no channel yet. In Slack, add the app to a channel to answer there.');
    expect([noChannels(teams, 'eng'), noChannels(slack, 'eng')]).toEqual(['No channel matches.', 'No channel matches.']);
  });
});

describe('how people ask', () => {
  it('names the app, and mentions in a channel only where channels are answered', () => {
    expect(slack.howPeopleAsk('Corfedo', true)).toBe(
      'People message Corfedo in Slack, or mention @Corfedo in a channel. The first time they ask, they link their Slack account.',
    );
    expect(slack.howPeopleAsk('Corfedo', false)).toBe(
      'People message Corfedo in Slack. The first time they ask, they link their Slack account.',
    );
    expect(teams.howPeopleAsk('Acme Code', true)).toBe(
      'People find Acme Code in the Teams app store and message it, or mention @Acme Code in a channel. The first time they ask, they link their Teams account.',
    );
    expect(teams.howPeopleAsk('Acme Code', false)).toBe(
      'People find Acme Code in the Teams app store and message it. The first time they ask, they link their Teams account.',
    );
  });

  it('names a provider’s workspace and its ID', () => {
    expect([slack.workspace, slack.workspaceId]).toEqual(['Slack workspace', 'Workspace ID']);
    expect([teams.workspace, teams.workspaceId]).toEqual(['Microsoft organization', 'Tenant ID']);
  });
});

describe('delivery failures', () => {
  it('explains known codes and shows other codes as the provider reported them', () => {
    expect(failureReason('installation_inactive', slack)?.text).toBe('The integration was suspended or removed, or its app was disabled.');
    expect(failureReason('msg_too_long', slack)).toEqual({ text: 'Slack refused it:', code: 'msg_too_long' });
    expect(failureReason(null, slack)).toBeUndefined();
    expect(failureReason('missing_scope', slack)?.text).toBe('Slack permissions are out of date.');
    expect(failureReason('BotDisabledByAdmin', teams)?.text).toBe('A Teams administrator blocked the app.');
    expect(failureReason('MessageWritesBlocked', teams)).toEqual({ text: 'Teams refused the reply:', code: 'MessageWritesBlocked' });
    expect(failureReason('AADSTS7000222', teams)?.text).toBe('The client secret expired. Add a new one in Microsoft Entra and enter it.');
    expect(failureReason('AADSTS1', teams)).toEqual({ text: 'Microsoft refused the request:', code: 'AADSTS1' });
    expect(failureReason('app_credential_missing', teams)).toEqual({ text: 'Corfedo has no credentials for the Teams app.' });
  });

  it('names Corfedo’s own codes as Corfedo’s, whichever the provider', () => {
    expect(failureReason('provider_unavailable', teams)).toEqual({ text: 'Corfedo can’t send answers to Microsoft Teams.' });
    expect(failureReason('missing_scope', teams)).toEqual({ text: 'Teams refused the reply:', code: 'missing_scope' });
  });
});

describe('recent questions', () => {
  const question = (change: Partial<BrowserQuestionHealth>): BrowserQuestionHealth => ({
    inboundId: 'q',
    receivedAt: '2026-10-26T12:00:00Z',
    source: 'DirectMessage',
    status: 'Received',
    attempts: 0,
    ...change,
  });
  const statuses: BrowserIntegrationQuestionStatus[] = [
    'Received',
    'Waiting',
    'Answering',
    'Answered',
    'IncompleteAnswer',
    'Stopped',
    'ReplySent',
    'NotAnswered',
  ];
  const reasons = Object.keys(questionReasonLabels) as BrowserIntegrationQuestionReason[];

  it('labels every status, and only an answered question is a success', () => {
    expect(statuses.map((status) => questionStatus({ status }).label)).toEqual([
      'Received',
      'Waiting',
      'Answering',
      'Answered',
      'Incomplete answer',
      'Stopped',
      'Reply sent',
      'Not answered',
    ]);
    expect(statuses.filter((status) => questionStatus({ status }).tone === 'success')).toEqual(['Answered']);
    expect(questionStatus({ status: 'IncompleteAnswer', reason: 'RunFailed' }).tone).toBe('warning');
    // Every status is a badge with an icon; expected outcomes are neutral.
    expect(statuses.filter((status) => !questionStatus({ status }).icon)).toEqual([]);
    expect(['Stopped', 'ReplySent'].map((status) => questionStatus({ status: status as BrowserIntegrationQuestionStatus }).tone)).toEqual([
      'default',
      'default',
    ]);
    expect(questionSourceLabels).toEqual({ DirectMessage: 'Direct message', ChannelMention: 'Channel mention' });
  });

  it('takes the tone of a question not answered from its reason', () => {
    const tone = (reason: BrowserIntegrationQuestionReason) => questionStatus({ status: 'NotAnswered', reason }).tone;
    expect(tone('InstallationSuspended')).toBe('default');
    expect(
      (
        [
          'ReauthorizationRequired',
          'AppDisabled',
          'InstallationInactive',
          'CannotPost',
          'EmptyQuestion',
          'FinishedWithoutAnswer',
          'LimitReached',
        ] as const
      ).map(tone),
    ).toEqual(Array(7).fill('warning'));
    expect((['ProcessingFailed', 'DeliveryFailed', 'RunFailed', 'NoResultRecorded'] as const).map(tone)).toEqual(Array(4).fill('danger'));
  });

  it('says why in the details, with the failure and its code last', () => {
    expect(questionDetail(question({ status: 'Answering', reason: 'Retrying', attempts: 2, errorCode: 'ratelimited' }), slack)).toEqual({
      text: 'Retrying after 2 failed attempts',
      failure: 'Slack limited the request rate.',
      code: undefined,
    });
    expect(questionDetail(question({ status: 'Answered', reason: 'DeliveredAfterRetries', attempts: 1 }), slack)).toEqual({
      text: 'Delivered after 1 failed attempt',
    });
    expect(
      questionDetail(question({ status: 'NotAnswered', reason: 'DeliveryFailed', attempts: 1, errorCode: 'msg_too_long' }), slack),
    ).toEqual({ text: 'Couldn’t be delivered', failure: 'Slack refused it:', code: 'msg_too_long' });
    expect(
      questionDetail(question({ status: 'NotAnswered', reason: 'DeliveryFailed', attempts: 5, errorCode: 'unexpected_error' }), slack),
    ).toEqual({ text: 'Couldn’t be delivered', failure: 'Something went wrong in Corfedo.', code: undefined });
    expect(questionDetail(question({ status: 'NotAnswered', reason: 'ProcessingFailed', errorCode: 'user_not_visible' }), slack)).toEqual({
      text: 'Couldn’t be processed',
      code: 'user_not_visible',
    });
    expect(questionDetail(question({ status: 'ReplySent', replyReason: 'LinkPrompt' }), slack)).toEqual({
      text: 'Asked to link their account',
    });
    expect(questionDetail(question({ status: 'NotAnswered', reason: 'NoResultRecorded' }), slack)).toEqual({ text: 'No result recorded' });
    expect(questionDetail(question({ status: 'Stopped', reason: 'ConversationDeleted' }), slack)).toEqual({ text: 'Conversation deleted' });
    // A failed run names its failure category, in words where it is known.
    expect(questionDetail(question({ status: 'NotAnswered', reason: 'RunFailed', errorCode: 'provider_authentication' }), teams)).toEqual({
      text: 'The run failed',
      failure: 'The AI provider rejected the connection’s credentials.',
      code: undefined,
      aiProvider: true,
    });
    expect(questionDetail(question({ status: 'NotAnswered', reason: 'RunFailed', errorCode: 'depth_exceeded' }), teams)).toEqual({
      text: 'The run failed',
      failure: 'Reason:',
      code: 'depth_exceeded',
    });
    expect(questionDetail(question({ status: 'NotAnswered', reason: 'RunFailed' }), teams)).toEqual({ text: 'The run failed' });
    // Only a failed run whose category names the AI provider leads to the AI providers.
    const leads = (change: Partial<BrowserQuestionHealth>) =>
      questionDetail(question({ status: 'NotAnswered', ...change }), teams)?.aiProvider ?? false;
    expect(
      [
        'provider_authentication',
        'provider_unavailable',
        'provider_rate_limited',
        'provider_rejected',
        'provider_disabled',
        'provider_endpoint_blocked',
      ].map((errorCode) => leads({ reason: 'RunFailed', errorCode })),
    ).toEqual(Array(6).fill(true));
    expect(leads({ status: 'IncompleteAnswer', reason: 'RunFailed', errorCode: 'provider_unavailable' })).toBe(true);
    expect([
      leads({ reason: 'RunFailed', errorCode: 'context_exhausted' }),
      leads({ reason: 'RunFailed' }),
      leads({ reason: 'DeliveryFailed', errorCode: 'provider_unavailable' }),
    ]).toEqual([false, false, false]);
    // Nothing to add to the status leaves the details blank.
    expect(questionDetail(question({ status: 'Answered' }), slack)).toBeUndefined();
    expect(questionDetail(question({ status: 'Stopped' }), slack)).toBeUndefined();
  });

  it('names every reason without semicolons', () => {
    expect(reasons).toHaveLength(16);
    for (const reason of reasons) expect(questionDetail(question({ status: 'NotAnswered', reason }), slack)?.text).toBeTruthy();
    expect(replyReasonLabels).toEqual({
      LinkPrompt: 'Asked to link their account',
      NoProfile: 'No profile chosen',
      ProfileUnavailable: 'Profile not available',
      SpendingLimit: 'Spending limit reached',
      DirectMessagesOnly: 'Answers only in direct messages',
      ChannelNotSelected: 'Channel not enabled',
      PermissionsMissing: 'Permissions out of date',
    });
    expect([...Object.values(questionReasonLabels), ...Object.values(replyReasonLabels)].filter((x) => x.includes(';'))).toEqual([]);
  });
});

describe('install', () => {
  const app = (change: Partial<BrowserSlackAppSummary>): BrowserSlackAppSummary => ({
    appId: 'a',
    kind: 'Tenant',
    name: 'Corfedo',
    ingress: 'Http',
    status: 'Ready',
    revision: '1',
    ...change,
  });

  // The integrations that are not removed, by the app each uses.
  const used = (...appIds: string[]) => appIds.map((appId) => ({ app: { appId } }));

  it('lets a Slack app be added to any number of Slack workspaces', () => {
    for (const kind of ['Tenant', 'Deployment'] as const)
      expect([slack.canAdd({ kind }, false), slack.canAdd({ kind }, true)]).toEqual([true, true]);
  });

  it('lets an own Teams app be added once, and an app provided by Corfedo to any number of Microsoft organizations', () => {
    expect([teams.canAdd({ kind: 'Tenant' }, false), teams.canAdd({ kind: 'Tenant' }, true)]).toEqual([true, false]);
    expect([teams.canAdd({ kind: 'Deployment' }, false), teams.canAdd({ kind: 'Deployment' }, true)]).toEqual([true, true]);
  });

  it('offers the ready apps that can be added, the workspace’s own first', () => {
    const apps = [
      app({ appId: 'd', kind: 'Deployment', name: 'Alpha' }),
      app({ appId: 'draft', status: 'Draft' }),
      app({ appId: 't', name: 'Zed' }),
    ];
    expect(addableApps(apps, slack, used('t', 'd')).map((x) => x.appId)).toEqual(['t', 'd']);
    expect(addableApps(apps, teams, []).map((x) => x.appId)).toEqual(['t', 'd']);
    expect(addableApps(apps, teams, used('t', 'd')).map((x) => x.appId)).toEqual(['d']);
  });

  it('continues setup at an app that can be added, then at an own app whose setup is not finished, then at a new app', () => {
    expect(setupStep([app({ appId: 'draft', status: 'Draft' }), app({ appId: 'd', kind: 'Deployment' })], slack, [])).toEqual({
      step: 'add',
      appId: 'd',
    });
    expect(setupStep([app({ appId: 'off', status: 'Disabled' }), app({ appId: 'draft', status: 'Draft' })], slack, [])).toEqual({
      step: 'continue',
      appId: 'draft',
    });
    // A disabled app is enabled on its page, so setup starts a new app.
    expect(setupStep([app({ appId: 'off', status: 'Disabled' })], slack, [])).toEqual({ step: 'new' });
    expect(setupStep([], slack, [])).toEqual({ step: 'new' });
  });

  it('continues Slack’s setup at the add page of an app in use', () => {
    expect(setupStep([app({ appId: 't' })], slack, used('t'))).toEqual({ step: 'add', appId: 't' });
  });

  it('continues Teams’ setup past an own app in use', () => {
    // With nothing else, Teams' setup starts another app.
    expect(setupStep([app({ appId: 't' })], teams, used('t'))).toEqual({ step: 'new' });
    expect(setupStep([app({ appId: 't' }), app({ appId: 'draft', status: 'Draft' })], teams, used('t'))).toEqual({
      step: 'continue',
      appId: 'draft',
    });
    expect(setupStep([app({ appId: 't' }), app({ appId: 'other' })], teams, used('t'))).toEqual({ step: 'add', appId: 'other' });
    // An own app whose integration was removed can be added again.
    expect(setupStep([app({ appId: 't' })], teams, [])).toEqual({ step: 'add', appId: 't' });
  });

  it('continues Teams’ setup at the add page of an app provided by Corfedo, in use or not', () => {
    const provided = app({ appId: 'd', kind: 'Deployment' });
    expect(setupStep([provided], teams, [])).toEqual({ step: 'add', appId: 'd' });
    expect(setupStep([provided], teams, used('d'))).toEqual({ step: 'add', appId: 'd' });
    // The own app in use does not count, so the app provided by Corfedo is the one to add.
    expect(setupStep([app({ appId: 't' }), provided], teams, used('t'))).toEqual({ step: 'add', appId: 'd' });
  });

  it('names the next step of each row that is not connected yet', () => {
    expect([appNextStep('Draft'), appNextStep('Ready'), appNextStep('Disabled')]).toEqual([
      'Continue setup',
      'Continue setup',
      'App settings',
    ]);
    expect([requestNextStep('Waiting'), requestNextStep('Granted')]).toEqual(['Open request', 'Finish adding']);
  });

  it('gives an own app its own row under Not connected yet while no integration uses it and no listed approval request is for it', () => {
    const apps = [
      app({ appId: 'used' }),
      app({ appId: 'draft', status: 'Draft' }),
      app({ appId: 'ready' }),
      app({ appId: 'off', status: 'Disabled' }),
      app({ appId: 'd', kind: 'Deployment' }),
    ];
    expect(unconnectedApps(apps, used('used'), []).map((x) => x.appId)).toEqual(['draft', 'ready', 'off']);
    // The request's row stands for its app, whatever the request's status.
    expect(unconnectedApps(apps, used('used'), [{ appId: 'ready' }]).map((x) => x.appId)).toEqual(['draft', 'off']);
    // A request for an app provided by Corfedo hides no row, since that app has none.
    expect(unconnectedApps(apps, used('used'), [{ appId: 'd' }]).map((x) => x.appId)).toEqual(['draft', 'ready', 'off']);
  });

  it('reads Slack’s redirect', () => {
    const state = '0f8fad5b-d9cb-469f-a165-70867728950e';
    expect(installCallback({ state: state.toUpperCase(), code: 'c' })).toEqual({ kind: 'complete', pendingInstallId: state, code: 'c' });
    expect(installCallback({ error: 'access_denied', state })).toEqual({ kind: 'cancelled' });
    expect(installCallback({ error: 'invalid_scope', state })).toEqual({ kind: 'refused', code: 'invalid_scope' });
    expect(installCallback({ state: 'acme.' + state, code: 'c' })).toEqual({ kind: 'invalid' });
  });

  it('says what to do after a refused install', () => {
    expect(installFailure('WorkspaceBoundToAnotherTenant').title).toBe('Slack workspace already connected');
    expect(installFailure('Expired').detail).toContain('Start again');
  });

  it('explains Slack’s refusal by its code', () => {
    expect(installFailure('SlackError', 'bad_client_secret').detail).toBe(
      'Slack rejected the app’s client secret. Enter the current one in the app settings, then try again.',
    );
    expect(installFailure('SlackError', 'team_not_found').detail).toBe(
      'Slack refused the request with team_not_found. Try again in a few minutes.',
    );
    expect(installFailure('SlackError').detail).toBe('Slack did not complete the request. Try again in a few minutes.');
    for (const code of [
      'invalid_code',
      'bad_redirect_uri',
      'invalid_client_id',
      'invalid_scope',
      'unapproved_scope',
      'ratelimited',
      'unreachable',
    ])
      expect(installFailure('SlackError', code).detail).not.toContain(';');
  });
});

describe('copy', () => {
  it('joins names', () => {
    expect([joinNames([]), joinNames(['A']), joinNames(['A', 'B'])]).toEqual(['', 'A', 'A and B']);
  });

  it('states what removing an integration removes, naming the provider’s workspace', () => {
    expect(removeConsequence(0, slack.workspace, 'Acme')).toBe(
      'People in the Slack workspace Acme stop getting answers, and answers in progress stop. No accounts are linked. This cannot be undone. Adding it again starts over.',
    );
    expect(removeConsequence(1, slack.workspace, 'Acme')).toContain('The one linked account is removed.');
    expect(removeConsequence(12, teams.workspace, 'Contoso')).toBe(
      'People in the Microsoft organization Contoso stop getting answers, and answers in progress stop. ' +
        'The 12 linked accounts are removed. This cannot be undone. Adding it again starts over.',
    );
  });
});

describe('Teams setup steps as text', () => {
  it('lists what a Microsoft administrator does with the app’s values, what to send back and what follows', () => {
    expect(
      teamsSetupText({
        name: 'Acme Code',
        messagingEndpoint: 'https://corfedo.example/webhooks/teams/acme/messages',
        redirectUrls: [
          'https://corfedo.example/integrations/teams/consent/callback',
          'https://corfedo.example/webhooks/teams/consent/callback',
          'https://corfedo.example/integrations/link/callback',
        ],
      }),
    ).toBe(`Corfedo setup for Microsoft Teams: Acme Code

1. Create the bot. In Azure, in your Microsoft organization’s directory, create an Azure Bot of type Single Tenant with a new app ID, set this messaging endpoint and add the Microsoft Teams channel. Without an Azure subscription, create the bot in the Teams Developer Portal instead and choose HTTPS endpoint for this messaging endpoint:
https://corfedo.example/webhooks/teams/acme/messages

2. In the Microsoft Entra admin center, open the app the bot registered. Add these Web redirect URLs:
https://corfedo.example/integrations/teams/consent/callback
https://corfedo.example/webhooks/teams/consent/callback
https://corfedo.example/integrations/link/callback
Then upload a certificate or add a client secret.

3. Send back the Application (client) ID, the Directory (tenant) ID, and the certificate with its private key or the client secret.

4. Upload the app package you will receive to your organization’s app catalog: in the Teams app store under Manage your apps, or in the Teams admin center under Manage apps. People find the app in Teams only after this.

5. You will receive a link to approve Corfedo for the organization.`);
  });
});

describe('app checks', () => {
  it('takes the later outcome', () => {
    expect(checkOutcome(null)).toBeUndefined();
    expect(checkOutcome({ succeededAt: '2026-10-25T10:00:00Z', failedAt: '2026-10-25T09:00:00Z', failureCode: 'invalid_auth' })).toEqual({
      ok: true,
      at: '2026-10-25T10:00:00Z',
    });
    expect(checkOutcome({ succeededAt: '2026-10-25T10:00:00Z', failedAt: '2026-10-25T11:00:00Z', failureCode: 'app_mismatch' })).toEqual({
      ok: false,
      at: '2026-10-25T11:00:00Z',
      code: 'app_mismatch',
    });
    expect(checkOutcome({ failedAt: '2026-10-25T11:00:00Z', failureCode: 'invalid_auth' })?.ok).toBe(false);
  });

  it('says what to do about a refused token', () => {
    expect(checkFailure('token_revoked').text).toContain('Create a new one');
    expect(checkFailure('ratelimited')).toEqual({ text: 'Slack refused the connection:', code: 'ratelimited' });
  });
});

describe('Teams admin consent', () => {
  const state = '0b5d3f6e-4d7c-4b8a-9f1e-2c3d4e5f6a7b',
    tenant = '6F0C3A41-0000-4000-8000-00000000000C';

  it('reads a granted, declined and incomplete consent redirect', () => {
    expect(consentCallback({ admin_consent: 'True', tenant, state })).toEqual({
      kind: 'complete',
      pendingBindingId: state,
      adminConsent: true,
      tenant: tenant.toLowerCase(),
      error: undefined,
    });
    expect(consentCallback({ error: 'access_denied', error_description: 'AADSTS65004', state })).toEqual({
      kind: 'complete',
      pendingBindingId: state,
      adminConsent: false,
      tenant: undefined,
      error: 'access_denied',
    });
    // A granted consent without its tenant is not one; a redirect without a valid state is incomplete.
    expect(consentCallback({ admin_consent: 'True', state })).toMatchObject({ kind: 'complete', adminConsent: false });
    expect(consentCallback({ admin_consent: 'True', tenant, state: 'other' })).toEqual({ kind: 'invalid' });
  });

  it('says what to do after each failed binding and offers to try again only where that can change the outcome', () => {
    expect(bindingFailure('ConsentNotFound')).toEqual({
      title: 'Approval not found',
      retry: true,
      detail: 'Microsoft has no approval for this app in that organization yet. It can take a few minutes. Try again.',
    });
    expect(bindingFailure('TenantMismatch')).toEqual({
      title: 'Another Microsoft organization',
      detail:
        'The approval came from another Microsoft organization. Your own Teams app works only in the organization that registered it.',
    });
    expect(bindingFailure('TenantBoundToAnotherTenant')).toEqual({
      title: 'Organization already connected',
      detail: 'This Microsoft organization is already connected to another Corfedo workspace.',
    });
    expect(bindingFailure('Declined').detail).toBe('Nothing was added. The approval was declined.');
    expect(bindingFailure('EntraError', 'AADSTS50020').detail).toBe('Microsoft refused the request with AADSTS50020.');
    expect(tokenFailure('AADSTS7000215').code).toBeUndefined();
    expect(tokenFailure('AADSTS1')).toEqual({ text: 'Microsoft refused the request:', code: 'AADSTS1' });
  });

  it('names each status of an approval request', () => {
    expect(Object.fromEntries(Object.entries(bindingStatusLabels).map(([status, label]) => [status, label.label]))).toEqual({
      Waiting: 'Waiting for approval',
      Granted: 'Approved',
      Declined: 'Declined',
      Confirmed: 'Added',
      Rejected: 'Rejected',
      Cancelled: 'Cancelled',
      Expired: 'Expired',
    });
    // An approved request is ready to add, not a warning.
    expect(bindingStatusLabels.Granted).toMatchObject({ tone: 'info', icon: readyToAddLabel.icon });
  });
});
