import type { BrowserIntegrationProvider } from '../../../api/generated';
import type { MarkName } from '../../../components/corfedo/brand/marks';

/** Each provider's product name and brand mark, for pages that only name an integration. Everything else about a provider is in its module. */
export const providerNames: Record<BrowserIntegrationProvider, string> = { Slack: 'Slack', Teams: 'Microsoft Teams' };
export const providerMarks: Record<BrowserIntegrationProvider, MarkName> = { Slack: 'slack', Teams: 'microsoft-teams' };
