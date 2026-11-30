import type {
  BrowserDeliveryHealth,
  BrowserIntegration,
  BrowserIntegrationChannelsData,
  BrowserIntegrationChannelsResponses,
  BrowserIntegrationData,
  BrowserIntegrationDeliveryHealthData,
  BrowserIntegrationDeliveryHealthResponses,
  BrowserIntegrationLink,
  BrowserIntegrationLinksData,
  BrowserIntegrationLinksResponses,
  BrowserIntegrationResponses,
  BrowserIntegrationsData,
  BrowserIntegrationsResponses,
  BrowserIntegrationSummary,
  BrowserQuestionHealth,
  BrowserSlackApp,
  BrowserSlackAppData,
  BrowserSlackAppResponses,
  BrowserSlackAppsData,
  BrowserSlackAppsResponses,
  BrowserSlackAppSummary,
  BrowserTeamsApp,
  BrowserTeamsAppData,
  BrowserTeamsAppResponses,
  BrowserTeamsAppsData,
  BrowserTeamsAppsResponses,
  BrowserTeamsAppSummary,
  BrowserTeamsBinding,
  BrowserTeamsBindingData,
  BrowserTeamsBindingResponses,
  BrowserTeamsBindingsData,
  BrowserTeamsBindingsResponses,
  BrowserTeamsIntegrationData,
  BrowserTeamsIntegrationResponses,
  BrowserWorkspaceChannel,
} from '../../api/generated';
import { get, type ExampleRoute } from '../example/client';
import { exampleProfileIds } from './aiSettings';
import { ago, company, days, exampleId, hours } from './example';
import {
  aiko,
  amara,
  daniel,
  fatima,
  grace,
  isabela,
  jonas,
  lars,
  maya,
  mateo,
  noah,
  oliver,
  priya,
  rahul,
  sofia,
  tomasz,
  wei,
  type Person,
} from './people';
import { payments, platform } from './repositories';

/**
 * The example workspace's integrations: engineering asks in Slack, the wider company in Microsoft
 * Teams, and two more are on their way: a Slack app for the partner workspace whose setup is not finished, and Acme Robotics, a subsidiary
 * with its own Microsoft organization, whose administrator has not approved Corfedo yet. Addresses follow the platform's
 * (SlackAddresses, TeamsAddresses, LinkAddresses) on the workspace's origin.
 */
const origin = `https://corfedo.${company.domain}`;
const hex = (id: string) => id.replaceAll('-', '');

const slackInstallation = exampleId('a0c0e100', 1),
  teamsInstallation = exampleId('a0c0e100', 2);
const slackApp = exampleId('a0c0e200', 1),
  partnerApp = exampleId('a0c0e200', 2),
  teamsApp = exampleId('a0c0e200', 3),
  roboticsApp = exampleId('a0c0e200', 4);
const roboticsRequest = exampleId('a0c0e600', 1);
// The Microsoft Entra IDs of the two Teams apps and of the organizations that registered them.
const acmeTenant = exampleId('a0c0e500', 1),
  roboticsTenant = exampleId('a0c0e500', 2);
const teamsApplication = exampleId('a0c0e500', 3),
  roboticsApplication = exampleId('a0c0e500', 4);

// Slack

const slackChannels = [
  { id: 'C04ENGHELP', name: 'eng-help' },
  { id: 'C05PAYONCALL', name: 'payments-oncall' },
  { id: 'C05PLATFORM', name: 'platform' },
];
// SlackManifest.BotScopes
const slackScopes = [
  'assistant:write',
  'chat:write',
  'im:history',
  'app_mentions:read',
  'files:write',
  'users:read',
  'channels:read',
  'groups:read',
];

const slackSummary = (): BrowserIntegrationSummary => ({
  installationId: slackInstallation,
  provider: 'Slack',
  externalWorkspaceId: 'T02ACME7Q',
  externalWorkspaceName: `${company.name} Engineering`,
  status: 'Active',
  installedAt: ago(61 * days),
  revision: '8',
  missingScopes: [],
  app: { appId: slackApp, name: 'Corfedo', own: true, disabled: false },
});

const slackAppSummary = (): BrowserSlackAppSummary => ({
  appId: slackApp,
  kind: 'Tenant',
  name: 'Corfedo',
  ingress: 'Http',
  slackAppId: 'A06CORFEDO',
  status: 'Ready',
  revision: '5',
});
const partnerAppSummary = (): BrowserSlackAppSummary => ({
  appId: partnerApp,
  kind: 'Tenant',
  name: 'Corfedo for partners',
  ingress: 'Http',
  status: 'Draft',
  revision: '1',
});

/** The manifest SlackManifest.Create writes for an app that Slack reaches over HTTP. */
function slackManifest(name: string, appId: string) {
  const request = `${origin}/webhooks/slack/${hex(appId)}`;
  return JSON.stringify({
    display_information: { name, description: 'Code questions answered with your Corfedo access.' },
    features: {
      app_home: { home_tab_enabled: false, messages_tab_enabled: true, messages_tab_read_only_enabled: false },
      bot_user: { display_name: name.replace(/[^\p{L}\p{N}'.]+/gu, ' ').trim(), always_online: true },
      agent_view: { agent_description: "Answers questions about your organisation's code with the access of the person who asks." },
    },
    oauth_config: {
      redirect_urls: [`${origin}/integrations/slack/install/callback`, `${origin}/link/callback`],
      scopes: { bot: slackScopes },
    },
    settings: {
      event_subscriptions: {
        bot_events: [
          'message.im',
          'app_mention',
          'app_home_opened',
          'app_context_changed',
          'agent_session_stopped',
          'app_uninstalled',
          'tokens_revoked',
        ],
        request_url: request,
      },
      interactivity: { is_enabled: true, request_url: request },
      org_deploy_enabled: false,
      socket_mode_enabled: false,
      token_rotation_enabled: false,
    },
  });
}

/** The engineering app, checked three hours ago, and the partner workspace's app, created this morning, with no credentials yet. */
function exampleSlackApp(appId: string): BrowserSlackApp {
  const urls = {
    requestUrl: `${origin}/webhooks/slack/${hex(appId)}`,
    installRedirectUrl: `${origin}/integrations/slack/install/callback`,
    linkRedirectUrl: `${origin}/link/callback`,
  };
  if (appId === slackApp)
    return {
      summary: slackAppSummary(),
      clientId: '2210417.6403152',
      clientSecretSet: true,
      signingSecretSet: true,
      appTokenSet: false,
      manifest: slackManifest('Corfedo', appId),
      ...urls,
      check: { succeededAt: ago(3 * hours) },
    };
  if (appId === partnerApp)
    return {
      summary: partnerAppSummary(),
      clientSecretSet: false,
      signingSecretSet: false,
      appTokenSet: false,
      manifest: slackManifest('Corfedo for partners', appId),
      ...urls,
    };
  throw new Error('This Slack app does not exist in the example workspace.');
}

/** Slack, installed two months ago, answers in three channels with the payments and platform repositories. */
const slackIntegration = (): BrowserIntegration => ({
  summary: slackSummary(),
  botUserId: 'U06CORFBOT',
  scopes: slackScopes,
  profile: { profileId: exampleProfileIds.default, name: 'Default', deleted: false, restrictedToGroups: false, groups: [] },
  selection: {
    mode: 'Only',
    repositoryIds: [...payments, ...platform].map((x) => x.repositoryId),
    repositories: [...payments, ...platform],
  },
  channels: slackChannels,
  channelMode: 'Selected',
  installedByActorId: jonas.actorId,
  installedByName: jonas.name,
  linkedAccountCount: 312,
});

// Microsoft Teams

const teamsChannels = [
  { id: '19:payments-incidents@thread.tacv2', name: 'Payments / Incidents' },
  { id: '19:mobile-releases@thread.tacv2', name: 'Mobile / Releases' },
  { id: '19:data-platform-questions@thread.tacv2', name: 'Data platform / Questions' },
];
// A channel the app was added to in Teams but that the integration does not answer in.
const teamsOtherChannel = { id: '19:data-platform-general@thread.tacv2', name: 'Data platform / General' };

const teamsSummary = (): BrowserIntegrationSummary => ({
  installationId: teamsInstallation,
  provider: 'Teams',
  externalWorkspaceId: acmeTenant,
  externalWorkspaceName: company.name,
  status: 'Active',
  installedAt: ago(24 * days),
  revision: '4',
  missingScopes: [],
  app: { appId: teamsApp, name: 'Corfedo', own: true, disabled: false },
});

const teamsAppSummary = (): BrowserTeamsAppSummary => ({
  appId: teamsApp,
  kind: 'Tenant',
  name: 'Corfedo',
  applicationId: teamsApplication,
  status: 'Ready',
  revision: '3',
});
const roboticsAppSummary = (): BrowserTeamsAppSummary => ({
  appId: roboticsApp,
  kind: 'Tenant',
  name: 'Corfedo Robotics',
  applicationId: roboticsApplication,
  status: 'Ready',
  revision: '2',
});

/** Acme's app with a certificate, and the app Acme Robotics registered with a client secret two days ago; both passed their check. */
function exampleTeamsApp(appId: string): BrowserTeamsApp {
  const urls = {
    messagingEndpoint: `${origin}/webhooks/teams/${hex(appId)}`,
    consentRedirectUrl: `${origin}/integrations/teams/consent/callback`,
    forwardedConsentRedirectUrl: `${origin}/webhooks/teams/consent/callback`,
    linkRedirectUrl: `${origin}/link/callback`,
  };
  if (appId === teamsApp)
    return {
      summary: teamsAppSummary(),
      homeTenantId: acmeTenant,
      credential: 'Certificate',
      ...urls,
      check: { succeededAt: ago(2 * hours) },
    };
  if (appId === roboticsApp)
    return {
      summary: roboticsAppSummary(),
      homeTenantId: roboticsTenant,
      credential: 'Secret',
      ...urls,
      check: { succeededAt: ago(2 * days + 30) },
    };
  throw new Error('This Teams app does not exist in the example workspace.');
}

/** The approval request for Acme Robotics, sent to its Microsoft administrator two days ago (TeamsAddresses.AdminConsent). */
function roboticsBinding(): BrowserTeamsBinding {
  const query = new URLSearchParams({
    client_id: roboticsApplication,
    scope: 'openid profile',
    redirect_uri: `${origin}/integrations/teams/consent/callback`,
    state: roboticsRequest,
  });
  return {
    pendingBindingId: roboticsRequest,
    appId: roboticsApp,
    appName: 'Corfedo Robotics',
    tenantName: `${company.name} Robotics`,
    status: 'Waiting',
    createdAt: ago(2 * days),
    expiresAt: ago(-5 * days),
    consentLink: `https://login.microsoftonline.com/${roboticsTenant}/v2.0/adminconsent?${query}`,
  };
}

/** Teams, added three weeks ago, answers in personal chats and three channels with every repository the person who asks can read. */
const teamsIntegration = (): BrowserIntegration => ({
  summary: teamsSummary(),
  botUserId: `28:${teamsApplication}`,
  scopes: [],
  profile: { profileId: exampleProfileIds.default, name: 'Default', deleted: false, restrictedToGroups: false, groups: [] },
  selection: { mode: 'All', repositoryIds: [], repositories: [] },
  channels: teamsChannels,
  channelMode: 'Selected',
  installedByActorId: maya.actorId,
  installedByName: maya.name,
  linkedAccountCount: 46,
});

// Activity and linked accounts of both integrations

type Question = Omit<BrowserQuestionHealth, 'inboundId' | 'receivedAt'>;
const asked = (
  person: Person,
  channel?: { id: string; name: string },
): Pick<Question, 'person' | 'source' | 'channelId' | 'channelName'> =>
  channel
    ? { person: person.name, source: 'ChannelMention', channelId: channel.id, channelName: channel.name }
    : { person: person.name, source: 'DirectMessage' };

/** The questions of the last hours, newest first; `n` numbers their inbound IDs. */
function health(n: number, questions: [minutes: number, question: Question][]): BrowserDeliveryHealth {
  return {
    lastEventAt: ago(questions[0]![0]),
    questions: questions.map(([minutes, question], i) => ({
      inboundId: exampleId('a0c0e300', n + i),
      receivedAt: ago(minutes),
      ...question,
    })),
  };
}

/** In Slack, one question waited for a retry, and one came from a person who has not linked their account yet. */
const slackHealth = () =>
  health(1, [
    [6, { ...asked(grace, slackChannels[1]), status: 'Answered', attempts: 1 }],
    [24, { ...asked(aiko), status: 'Answered', attempts: 1 }],
    [51, { ...asked(wei, slackChannels[0]), status: 'ReplySent', replyReason: 'LinkPrompt', attempts: 1 }],
    [2 * hours + 5, { ...asked(daniel, slackChannels[2]), status: 'Answered', reason: 'DeliveredAfterRetries', attempts: 3 }],
    [3 * hours + 40, { ...asked(fatima), status: 'Answered', attempts: 1 }],
  ]);

/** In Teams, a question in a channel the integration does not answer in got a reply that says so. */
const teamsHealth = () =>
  health(101, [
    [12, { ...asked(tomasz, teamsChannels[0]), status: 'Answered', attempts: 1 }],
    [47, { ...asked(isabela), status: 'Answered', attempts: 1 }],
    [1 * hours + 30, { ...asked(amara, teamsChannels[1]), status: 'Answered', attempts: 1 }],
    [2 * hours + 50, { ...asked(noah, teamsOtherChannel), status: 'ReplySent', replyReason: 'ChannelNotSelected', attempts: 1 }],
    [4 * hours + 15, { ...asked(lars, teamsChannels[2]), status: 'Answered', attempts: 1 }],
  ]);

const links = (n: number, people: Person[], name: (person: Person) => string, start: number): BrowserIntegrationLink[] =>
  people.map((person, i) => ({
    linkId: exampleId('a0c0e400', n + i),
    externalDisplayName: name(person),
    actorId: person.actorId,
    actorName: person.name,
    linkedAt: ago((start - i * 3) * days),
  }));
const slackLinks = () =>
  links(1, [priya, tomasz, aiko, fatima, grace, mateo, rahul, daniel], (person) => person.name.toLowerCase().replace(' ', '.'), 58);
const teamsLinks = () => links(101, [maya, tomasz, amara, lars, isabela, oliver, sofia], (person) => person.name, 23);

/** The channels an administrator can choose from; the app is not in every one of them. */
const choosable = (channels: { id: string; name: string }[], more: BrowserWorkspaceChannel[]): BrowserWorkspaceChannel[] => [
  ...channels.map((x) => ({ ...x, private: false, member: true })),
  ...more,
];

const integrations = {
  [slackInstallation]: {
    summary: slackSummary,
    entry: slackIntegration,
    health: slackHealth,
    links: slackLinks,
    channels: () =>
      choosable(slackChannels, [
        { id: 'C06MOBILE', name: 'mobile', private: false, member: false },
        { id: 'G07SECURITY', name: 'security-incidents', private: true, member: false },
      ]),
  },
  [teamsInstallation]: {
    summary: teamsSummary,
    entry: teamsIntegration,
    health: teamsHealth,
    links: teamsLinks,
    channels: () =>
      choosable(teamsChannels, [
        { ...teamsOtherChannel, private: false, member: true },
        { id: '19:security-general@thread.tacv2', name: 'Security / General', private: false, member: false },
      ]),
  },
};
const found = (installationId: string) => {
  const integration = integrations[installationId];
  if (!integration) throw new Error('This integration does not exist in the example workspace.');
  return integration;
};

export const integrationRoutes = (): ExampleRoute[] => [
  get<BrowserIntegrationsData, BrowserIntegrationsResponses>('/web-api/integrations/installations', ({ query }) => ({
    installations: query.text('uninstalled') === 'true' ? [] : [slackSummary(), teamsSummary()],
  })),
  get<BrowserIntegrationData, BrowserIntegrationResponses>('/web-api/integrations/installations/{installationId}', ({ path }) =>
    found(path.installationId).entry(),
  ),
  get<BrowserIntegrationDeliveryHealthData, BrowserIntegrationDeliveryHealthResponses>(
    '/web-api/integrations/installations/{installationId}/delivery-health',
    ({ path }) => found(path.installationId).health(),
  ),
  get<BrowserIntegrationLinksData, BrowserIntegrationLinksResponses>(
    '/web-api/integrations/installations/{installationId}/links',
    ({ path }) => ({ links: found(path.installationId).links() }),
  ),
  get<BrowserIntegrationChannelsData, BrowserIntegrationChannelsResponses>(
    '/web-api/integrations/installations/{installationId}/channels',
    ({ path }) => ({ truncated: false, channels: found(path.installationId).channels() }),
  ),
  get<BrowserTeamsIntegrationData, BrowserTeamsIntegrationResponses>(
    '/web-api/integrations/teams/installations/{installationId}',
    ({ path }) => {
      if (path.installationId !== teamsInstallation) throw new Error('This Teams integration does not exist in the example workspace.');
      return { personalChatThreads: true };
    },
  ),
  get<BrowserSlackAppsData, BrowserSlackAppsResponses>('/web-api/integrations/slack/apps', () => ({
    apps: [slackAppSummary(), partnerAppSummary()],
  })),
  get<BrowserSlackAppData, BrowserSlackAppResponses>('/web-api/integrations/slack/apps/{appId}', ({ path }) => exampleSlackApp(path.appId)),
  get<BrowserTeamsAppsData, BrowserTeamsAppsResponses>('/web-api/integrations/teams/apps', () => ({
    apps: [teamsAppSummary(), roboticsAppSummary()],
  })),
  get<BrowserTeamsAppData, BrowserTeamsAppResponses>('/web-api/integrations/teams/apps/{appId}', ({ path }) => exampleTeamsApp(path.appId)),
  get<BrowserTeamsBindingsData, BrowserTeamsBindingsResponses>('/web-api/integrations/teams/bindings', () => ({
    bindings: [roboticsBinding()],
  })),
  get<BrowserTeamsBindingData, BrowserTeamsBindingResponses>('/web-api/integrations/teams/bindings/{pendingBindingId}', ({ path }) => {
    if (path.pendingBindingId !== roboticsRequest) throw new Error('This approval request does not exist in the example workspace.');
    return roboticsBinding();
  }),
];
