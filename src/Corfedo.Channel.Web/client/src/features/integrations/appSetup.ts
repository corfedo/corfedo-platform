import type { BrowserIntegrationProvider, BrowserSlackAppIngress } from '../../api/generated';
import type { AppUse } from './AppParts';
import type { ProviderApp } from './providers/provider';

/**
 * The two phases of setting up a provider with an app of the workspace's own, as the path under the page title names them: the app, which
 * the setup page and the app page cover, then adding it, which the add page covers.
 */
export const setupPhases: Record<BrowserIntegrationProvider, readonly [string, string]> = {
  Slack: ['Create the Slack app', 'Add it to your Slack workspace'],
  Teams: ['Register the Teams app', 'Add it to your Microsoft organization'],
};

/**
 * The titles of the steps the setup page holds, in order. The app page lists them as done above its own steps, which are numbered on from them.
 */
export const setupPageSteps = {
  Slack: { reach: 'Choose how Slack reaches Corfedo', name: 'Name the app' },
  Teams: { name: 'Name the app' },
} as const;

/** How Slack reaches Corfedo, as the setup page's choice names each way. */
export const slackReach: Record<BrowserSlackAppIngress, string> = { Http: 'Request URL', Socket: 'Socket Mode' };

/**
 * Whether an app is still being set up: an own app that is not disabled and that no integration, present or removed, ever used. Its page
 * then shows its setup steps, and its add page the setup's path. `undefined` while its use is not known yet.
 */
export function settingUp(app: Pick<ProviderApp, 'kind' | 'status'>, use: Pick<AppUse, 'everUsed'>): boolean | undefined {
  if (app.kind !== 'Tenant' || app.status === 'Disabled') return false;
  return use.everUsed === undefined ? undefined : !use.everUsed;
}
