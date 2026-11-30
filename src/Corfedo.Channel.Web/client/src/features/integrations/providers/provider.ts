import type { ComponentType, ReactNode } from 'react';
import type { BrowserDeliveryHealth, BrowserIntegration } from '../../../api/generated';
import type { SecurityScope } from '../../../app/security';

/** A failure in words where its code is known; otherwise the provider's prefix with the code. */
export type FailureText = { text: string; code?: string };

/**
 * What the integration page shows only for one provider: its own actions, a callout for its own states, a notice of a failed action and its
 * own settings rows in the Answers section.
 */
export type InstallationParts = { menuItems?: ReactNode; callout?: ReactNode; notice?: ReactNode; answers?: ReactNode };

/** An app as the pages that list, choose or set up apps need it, whatever its provider. */
export type ProviderApp = {
  appId: string;
  kind: 'Deployment' | 'Tenant';
  name: string;
  status: 'Draft' | 'Ready' | 'Disabled';
  revision: string;
};

/** The pages of one provider's apps: setting one up, an app, and adding an app to the provider's workspace. */
export type ProviderRoutes = {
  newApp: '/settings/integrations/slack/apps/new' | '/settings/integrations/teams/apps/new';
  app: '/settings/integrations/slack/apps/$appId' | '/settings/integrations/teams/apps/$appId';
  add: '/settings/integrations/slack/apps/$appId/install' | '/settings/integrations/teams/apps/$appId/install';
};

/**
 * What the integration pages, delivery health and the link pages say about one provider. Shared copy names no provider; each provider's
 * names, routes, failure codes and page parts live in its own module.
 */
export type IntegrationProviderUi = {
  /** The product: "Slack", "Microsoft Teams". */
  name: string;
  /** The line of its tile on Add integration. */
  line: string;
  /** Where people ask Corfedo: "Slack", "Teams". */
  chat: string;
  /** Where people sign in to link their account: "Slack", "Microsoft". */
  signIn: string;
  /** What an integration connects, as administrators name it: "Slack workspace", "Microsoft organization". */
  workspace: string;
  /** The label of the provider's ID for it: "Workspace ID", "Tenant ID". */
  workspaceId: string;
  /** The same, as people who ask know it: "Slack workspace", "organization". */
  peopleWorkspace: string;
  /** An account people link: "Slack account". */
  account: string;
  /** The app an integration answers through: "Slack app". */
  app: string;
  /** The workspace's own app, as its kind reads: "Your Slack app". */
  ownApp: string;
  /** The title of setting up an app: "Set up Slack". */
  setUp: string;
  /** Adding an app to the provider's workspace, as a title and its action: "Add to a Slack workspace". */
  addTo: string;
  /** The same for an app already in use: "Add to another Slack workspace". */
  addToAnother: string;
  /** An app in use nowhere: "Not added to a Slack workspace yet." */
  notAdded: string;
  /** Whether the app can be added now; `inUse` says whether an integration that is not removed uses it. */
  canAdd: (app: Pick<ProviderApp, 'kind'>, inUse: boolean) => boolean;
  /** Why an app in use cannot be added again, for a provider whose `canAdd` refuses one. */
  addedOnce?: string;
  routes: ProviderRoutes;
  /** Removes an own app no integration uses or used, at the revision the caller saw. */
  removeApp: (scope: SecurityScope, app: Pick<ProviderApp, 'appId' | 'revision'>) => Promise<unknown>;
  /** What removing an app deletes and cancels, for its confirmation. */
  appRemoved: string;
  /** A channel's name as people see it in the provider. */
  channelName: (name: string) => string;
  /** How people ask the app named `app`; `channels` says whether mentions in channels are answered. */
  howPeopleAsk: (app: string, channels: boolean) => string;
  /** The line under "Only the channels you choose", when the choice leaves something of this provider out. */
  selectedChannels?: string;
  /** The line under "Every channel the app is in". */
  allChannels: string;
  /** What to do so that the app answers in a channel it is not in. */
  addToChannel: string;
  /** A delivery or reply the provider refused, in words where its code is known. */
  refusal: (code: string) => FailureText;
  /** Delivery health rows only this provider has. */
  HealthRows?: ComponentType<{ health: BrowserDeliveryHealth }>;
  /** The integration page's parts only this provider has; called once per render of the page. */
  useInstallation?: (entry: BrowserIntegration, writable: boolean) => InstallationParts;
};
