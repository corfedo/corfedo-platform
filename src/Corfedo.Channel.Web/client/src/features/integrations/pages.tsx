import { getRouteApi } from '@tanstack/react-router';
import { IntegrationPage } from './IntegrationPage';
import { IntegrationPickerPage, IntegrationsPage } from './IntegrationsPage';
import { InstallCallbackPage, InstallSlackAppPage, NewSlackAppPage } from './SetupPages';
import { SlackAppPage } from './SlackAppPage';
import { TeamsAppPage } from './TeamsAppPage';
import { AddToTeamsPage, ConsentCallbackPage, NewTeamsAppPage, TeamsBindingPage } from './TeamsSetupPages';

// Route components of the integration settings pages and the install and consent callbacks, loaded as one chunk.
const integration = getRouteApi('/workspace/settings/integrations/$integrationId');
const app = getRouteApi('/workspace/settings/integrations/slack/apps/$appId');
const install = getRouteApi('/workspace/settings/integrations/slack/apps/$appId/install');
const teamsApp = getRouteApi('/workspace/settings/integrations/teams/apps/$appId');
const addToTeams = getRouteApi('/workspace/settings/integrations/teams/apps/$appId/install');
const teamsBinding = getRouteApi('/workspace/settings/integrations/teams/requests/$requestId');

export const Integrations = IntegrationsPage;
export const NewIntegration = IntegrationPickerPage;
export function Integration() {
  const { integrationId } = integration.useParams();
  return <IntegrationPage key={integrationId} integrationId={integrationId} />;
}
export const NewSlackApp = NewSlackAppPage;
export function SlackApp() {
  const { appId } = app.useParams();
  return <SlackAppPage key={appId} appId={appId} />;
}
export function InstallSlackApp() {
  const { appId } = install.useParams();
  return <InstallSlackAppPage key={appId} appId={appId} />;
}
export const InstallCallback = InstallCallbackPage;
export const NewTeamsApp = NewTeamsAppPage;
export function TeamsApp() {
  const { appId } = teamsApp.useParams();
  return <TeamsAppPage key={appId} appId={appId} />;
}
export function AddToTeams() {
  const { appId } = addToTeams.useParams();
  return <AddToTeamsPage key={appId} appId={appId} />;
}
export function TeamsBinding() {
  const { requestId } = teamsBinding.useParams();
  return <TeamsBindingPage key={requestId} requestId={requestId} />;
}
export const ConsentCallback = ConsentCallbackPage;
