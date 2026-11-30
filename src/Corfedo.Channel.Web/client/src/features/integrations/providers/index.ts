import type { BrowserIntegrationProvider } from '../../../api/generated';
import type { IntegrationProviderUi } from './provider';
import { slack } from './slack';
import { teams } from './teams';

export type { FailureText, InstallationParts, IntegrationProviderUi, ProviderApp, ProviderRoutes } from './provider';

/** The providers in the order Add integration offers them. */
export const providerOrder: readonly BrowserIntegrationProvider[] = ['Slack', 'Teams'];

/** Each provider's names, failure codes and page parts; a provider without an entry does not compile. */
export const providers: Record<BrowserIntegrationProvider, IntegrationProviderUi> = { Slack: slack, Teams: teams };
