import { useEffect, useRef, useState, useSyncExternalStore, type ComponentType, type CSSProperties, type ReactNode } from 'react';
import {
  type AsyncRouteComponent,
  createRootRouteWithContext,
  createRoute,
  createRouter,
  lazyRouteComponent,
  Link,
  notFound,
  Outlet,
  redirect,
  useParams,
  useRouter,
  useRouterState,
} from '@tanstack/react-router';
import { QueryClientProvider } from '@tanstack/react-query';
import type { BrowserSession } from '../api/generated';
import { BrowserSecurity, type SecurityScope } from './security';
import { connectivity, useConnection } from './connectivity';
import { ConnectionBanner } from './shell/ConnectionBanner';
import { NetworkError } from '../api/http';
import { ScopeContext, useSecurityScope } from './context';
import { currentWorkspace } from './tenants';
import { preferenceKey, usePreference } from './preferences';
import { AppSidebar, sidebarBounds } from './shell/AppSidebar';
import { usePanelWidth } from '../components/corfedo/ResizeHandle';
import { AskScope } from '../components/corfedo/AskCorfedo';
import { PageFrame } from '../components/corfedo/PageFrame';
import { NotFound } from '../components/corfedo/NotFound';
import { Brand, Failure, Loading, PageTitle } from '../components/Primitives';
import { RotateCwIcon, SearchIcon } from 'lucide-react';
import { codeSearch as codeBrowserSearch } from '../features/repositories/code/url';
import { cursorSearch, decimalParams, groupSearch, memberSearch, oneOf, searchSerialization, uuidParams } from '../routes/search';
import { optionIds } from '../features/sources/options';
import { providerOptionSlugs } from '../features/aiSettings/model';
import { signInOptionSlugs } from '../features/setup/templates';
import { tenantQuery } from '../features/access/queries';
import { traceLevelsQuery } from '../features/runs/queries';
import { General } from '../features/access/General';
import { Members } from '../features/access/Members';
import { SettingsLayout } from '../features/settings/SettingsLayout';
import { OverviewPage as SettingsOverview } from '../features/settings/OverviewPage';
import { clientSearch } from '../features/connect/channels';
import { apiKeysRedirect, connectMcpRedirect } from '../features/connect/redirects';
import { searchParams } from '../features/search/url';
import {
  advisoriesSearch,
  dependenciesSearch,
  detailSearch,
  findingsSearch,
  packageSearch,
  packagesSearch,
} from '../features/security/search';
import { directorySearch, processingSearch } from '../features/repositories/search';
import { repositoryRewrite } from '../features/repositories/address';
import { threadSearch, threadsSearch } from '../features/conversations/url';
import { agentRunsSearch, runsSearch, traceSearch } from '../features/runs/url';
import { auditSearch } from '../features/audit/url';
import type { Handoffs } from './handoff';
import type { SearchExample } from '../features/search/Landing';
import type { PreviewEntry } from '../components/corfedo/PreviewHost';
import { Button } from '@/components/ui/button';
import { SidebarInset, SidebarProvider, SidebarTrigger } from '@/components/ui/sidebar';
import { TooltipProvider } from '@/components/ui/tooltip';
import { renderPool } from '@/lib/render-worker/client';

/**
 * What an entry point adds to the workspace pages; without them every page shows the session's workspace. `banner` shows above every
 * workspace page. `settings` is the scope the Settings pages and their loaders use, the component they render in and the heading of the
 * sidebar's Settings sections. `thread` is the scope and page of a thread that another scope holds, and `run` the scope of a run that another scope holds, whose trace
 * opens there. `sidebar` is a section below the
 * recent conversations. `landing` shows on the conversation landing below its jump row and `landingIntro` under its heading. `searchExamples` replace the search landing's examples from the workspace.
 */
export type RouterParts = {
  banner?: ComponentType;
  searchExamples?: SearchExample[];
  settings?: (
    security: BrowserSecurity,
  ) => { scope: SecurityScope; Frame: ComponentType<{ children: ReactNode }>; heading: string } | undefined;
  thread?: (security: BrowserSecurity, threadId: string) => { scope: SecurityScope; Page: ComponentType } | undefined;
  run?: (security: BrowserSecurity, runId: string) => { scope: SecurityScope } | undefined;
  sidebar?: ComponentType;
  landing?: ComponentType;
  landingIntro?: ComponentType;
};
type RouterContext = {
  security: BrowserSecurity;
  session: BrowserSession;
  parts: RouterParts;
  logout: () => Promise<void>;
  refresh: (destination?: (session: BrowserSession) => string | undefined) => Promise<void>;
};
// Every lazily loaded page, which `preloadPages` loads ahead of time.
const pages: AsyncRouteComponent<unknown>[] = [];
const root = createRootRouteWithContext<RouterContext>()({
  component: Shell,
  errorComponent: ({ error }) => <RootError error={error} />,
  // The root has no not-found page, so a route that rejects its parameters shows the router's default one in its parent layout.
});
// Pages for a signed-in actor without a membership in this host's workspace share a simple layout without the workspace sidebar.
const standalone = createRoute({ getParentRoute: () => root, id: 'standalone', component: StandaloneLayout });
const welcome = createRoute({
  getParentRoute: () => standalone,
  path: '/welcome',
  beforeLoad: ({ context }) => {
    if (currentWorkspace(context.session)) throw redirect({ to: '/', replace: true });
    context.security.select();
  },
  component: () => {
    const { session } = welcome.useRouteContext();
    switch (session.standing) {
      case 'Suspended':
        return (
          <>
            <PageTitle title="Membership suspended">You are signed in, but your membership in this workspace is suspended.</PageTitle>
            <p className="text-muted-foreground">
              Signing in again does not restore it. Ask a workspace administrator to restore your membership.
            </p>
          </>
        );
      case 'DirectoryDeactivated':
        return (
          <>
            <PageTitle title="Access turned off">
              You are signed in, but your organization’s directory turned off your access to this workspace.
            </PageTitle>
            <p className="text-muted-foreground">
              Ask your organization’s administrator to turn it on again in the directory, then sign in again.
            </p>
          </>
        );
      case 'NotProvisioned':
        return (
          <>
            <PageTitle title="No access to this workspace">
              You are signed in, but your organization’s directory has not given you access to this workspace.
            </PageTitle>
            <p className="text-muted-foreground">
              Ask your organization’s administrator to assign you to Corfedo in the directory, then sign in again.
            </p>
          </>
        );
      case 'RemovedByDirectory':
        return (
          <>
            <PageTitle title="Removed from this workspace">
              You are signed in, but your organization’s directory removed you from this workspace.
            </PageTitle>
            <p className="text-muted-foreground">
              Ask your organization’s administrator to assign you to Corfedo in the directory again, then sign in again.
            </p>
          </>
        );
      default:
        return (
          <>
            <PageTitle title="No access to this workspace">
              You are signed in, but your sign-in does not meet this workspace’s admission conditions.
            </PageTitle>
            <p className="text-muted-foreground">
              Membership follows from the workspace’s sign-in connection. Ask a workspace administrator which account or group admits you,
              then sign in with it.
            </p>
          </>
        );
    }
  },
});
// Every workspace page belongs to the workspace of this host; an actor without a membership there sees the no-access page. The shell's
// navigation reads the overview and the trace levels, so both are read before it is shown.
const tenant = createRoute({
  getParentRoute: () => root,
  id: 'workspace',
  beforeLoad: ({ context }) => {
    const workspace = currentWorkspace(context.session);
    if (!workspace) throw redirect({ to: '/welcome', replace: true });
    return { scope: context.security.select(workspace) };
  },
  loader: async ({ context }) => {
    await Promise.all([
      context.scope.queries.prefetchQuery(tenantQuery(context.scope)),
      context.scope.queries.prefetchQuery(traceLevelsQuery(context.scope)),
    ]);
    context.scope.assertCurrent();
  },
  component: TenantLayout,
  pendingComponent: () => (
    <Page>
      <Loading>Loading workspace…</Loading>
    </Page>
  ),
});
// An address no other workspace route matches is not found inside the workspace layout, which keeps the sidebar.
const unknownPage = createRoute({ getParentRoute: () => tenant, path: '$', component: PageNotFound });
// The conversation is the tenant landing.
const landing = createRoute({
  getParentRoute: () => tenant,
  path: '/',
  component: lazyPage(() => import('../features/conversations/LandingPage'), 'LandingPage'),
});
const conversationRoutes = [
  createRoute({
    getParentRoute: () => tenant,
    path: '/threads',
    validateSearch: threadsSearch,
    component: lazyPage(() => import('../features/conversations/list/ThreadsPage'), 'ThreadsPage'),
  }),
  // A thread another scope holds opens in that scope, with the page its part provides.
  createRoute({
    getParentRoute: () => tenant,
    path: '/threads/$threadId',
    params: { parse: uuidParams('threadId') },
    validateSearch: threadSearch,
    beforeLoad: ({ context, params }) => {
      const part = context.parts.thread?.(context.security, params.threadId);
      return part ? { scope: part.scope } : {};
    },
    component: ThreadRoute,
  }),
];
const ThreadPage = lazyPage(() => import('../features/conversations/thread/ThreadPage'), 'ThreadPage');
// Runs and traces.
const runPages = () => import('../features/runs/pages');
const TracePage = lazyPage(runPages, 'TracePage');
const runRoutes = [
  createRoute({ getParentRoute: () => tenant, path: '/traces', validateSearch: runsSearch, component: lazyPage(runPages, 'RunsPage') }),
  // A run another scope holds opens in that scope.
  createRoute({
    getParentRoute: () => tenant,
    path: '/traces/$runId',
    params: { parse: uuidParams('runId') },
    validateSearch: traceSearch,
    beforeLoad: ({ context, params }) => {
      const part = context.parts.run?.(context.security, params.runId);
      return part ? { scope: part.scope } : {};
    },
    component: TraceRoute,
  }),
];
// Settings shows the scope its part provides, if any: its pages and loaders use that scope, and every other route keeps the session's workspace.
const settings = createRoute({
  getParentRoute: () => tenant,
  path: '/settings',
  beforeLoad: settingsScope,
  component: () => (
    <SettingsFrame>
      <SettingsLayout />
    </SettingsFrame>
  ),
});
const settingsIndex = createRoute({ getParentRoute: () => settings, path: '/', component: SettingsOverview });
const workspace = createRoute({ getParentRoute: () => settings, path: '/workspace', component: General });
const privacy = createRoute({ getParentRoute: () => settings, path: '/privacy', component: lazyPage(runPages, 'PrivacyPage') });
// The traces table and a trace, which fills the page beside its details, are wider than the settings frame, so they sit outside it; their paths keep
// the settings sidebar.
const AgentRunsPage = lazyPage(runPages, 'AgentRunsPage');
const agentRuns = createRoute({
  getParentRoute: () => tenant,
  path: '/settings/traces',
  validateSearch: agentRunsSearch,
  beforeLoad: settingsScope,
  component: () => (
    <SettingsFrame>
      <AgentRunsPage />
    </SettingsFrame>
  ),
});
const AgentRunTracePage = lazyPage(runPages, 'AgentRunTracePage');
const agentRunTrace = createRoute({
  getParentRoute: () => tenant,
  path: '/settings/traces/$runId',
  params: { parse: uuidParams('runId') },
  validateSearch: traceSearch,
  beforeLoad: settingsScope,
  component: () => (
    <SettingsFrame>
      <AgentRunTracePage />
    </SettingsFrame>
  ),
});
const auditLog = createRoute({
  getParentRoute: () => settings,
  path: '/audit',
  validateSearch: auditSearch,
  component: lazyPage(() => import('../features/audit/AuditLogPage'), 'AuditLogPage'),
});
const clientAccess = createRoute({
  getParentRoute: () => settings,
  path: '/client-access',
  component: lazyPage(() => import('../features/settings/ClientAccessPage'), 'ClientAccessPage'),
});
const networkAccess = createRoute({
  getParentRoute: () => settings,
  path: '/network-access',
  component: lazyPage(() => import('../features/settings/NetworkAccessPage'), 'NetworkAccessPage'),
});
const members = createRoute({
  getParentRoute: () => settings,
  path: '/members',
  validateSearch: memberSearch,
  staticData: { list: true },
  component: () => {
    const search = members.useSearch();
    return <Members search={search} />;
  },
});
const memberPages = () => import('../features/access/pages');
const member = createRoute({
  getParentRoute: () => settings,
  path: '/members/$actorId',
  params: { parse: uuidParams('actorId') },
  component: lazyPage(memberPages, 'MemberDetail'),
});
const signInPages = () => import('../features/signin/pages');
const signIn = createRoute({ getParentRoute: () => settings, path: '/sign-in', component: lazyPage(signInPages, 'SignIn') });
const newSignIn = createRoute({ getParentRoute: () => settings, path: '/sign-in/new', component: lazyPage(signInPages, 'NewSignIn') });
const setupSignIn = createRoute({
  getParentRoute: () => settings,
  path: '/sign-in/new/$template',
  params: {
    parse: ({ template }: { template: string }) => {
      const known = oneOf(signInOptionSlugs, template);
      if (!known) throw notFound();
      return { template: known };
    },
  },
  notFoundComponent: () => (
    <NotFound title="Page not found" action={<Link to="/settings/sign-in/new">Add connection</Link>}>
      This link names a sign-in type that isn’t available.
    </NotFound>
  ),
  component: lazyPage(signInPages, 'SetupSignIn'),
});
const signInConnection = createRoute({
  getParentRoute: () => settings,
  path: '/sign-in/$connectionId',
  params: { parse: uuidParams('connectionId') },
  component: lazyPage(signInPages, 'SignInConnection'),
});
const signInProvisioning = createRoute({
  getParentRoute: () => settings,
  path: '/sign-in/$connectionId/provisioning',
  params: { parse: uuidParams('connectionId') },
  component: lazyPage(signInPages, 'SignInProvisioning'),
});
const serviceAccountPages = () => import('../features/serviceAccounts/pages');
const serviceAccounts = createRoute({
  getParentRoute: () => settings,
  path: '/service-accounts',
  validateSearch: cursorSearch,
  staticData: { list: true },
  component: lazyPage(serviceAccountPages, 'ServiceAccounts'),
});
const newServiceAccount = createRoute({
  getParentRoute: () => settings,
  path: '/service-accounts/new',
  component: lazyPage(serviceAccountPages, 'NewServiceAccount'),
});
const serviceAccount = createRoute({
  getParentRoute: () => settings,
  path: '/service-accounts/$actorId',
  params: { parse: uuidParams('actorId') },
  component: lazyPage(serviceAccountPages, 'ServiceAccountDetail'),
});
const groupPages = () => import('../features/groups/pages');
const groups = createRoute({
  getParentRoute: () => settings,
  path: '/groups',
  validateSearch: groupSearch,
  staticData: { list: true },
  component: lazyPage(groupPages, 'Groups'),
});
const group = createRoute({
  getParentRoute: () => settings,
  path: '/groups/$groupId',
  params: { parse: uuidParams('groupId') },
  component: lazyPage(groupPages, 'GroupDetail'),
});
const addGroupMembers = createRoute({
  getParentRoute: () => settings,
  path: '/groups/$groupId/members/add',
  params: { parse: uuidParams('groupId') },
  component: lazyPage(groupPages, 'AddMembers'),
});
const addGroupRepositories = createRoute({
  getParentRoute: () => settings,
  path: '/groups/$groupId/repositories/add',
  params: { parse: uuidParams('groupId') },
  component: lazyPage(groupPages, 'AddRepositories'),
});
const aiPages = () => import('../features/aiSettings/pages');
const aiProviders = createRoute({ getParentRoute: () => settings, path: '/ai/providers', component: lazyPage(aiPages, 'Providers') });
const newAiProvider = createRoute({
  getParentRoute: () => settings,
  path: '/ai/providers/new',
  component: lazyPage(aiPages, 'NewProvider'),
});
const setupAiProvider = createRoute({
  getParentRoute: () => settings,
  path: '/ai/providers/new/$kind',
  params: {
    parse: ({ kind }: { kind: string }) => {
      const known = oneOf(providerOptionSlugs, kind);
      if (!known) throw notFound();
      return { kind: known };
    },
  },
  notFoundComponent: () => (
    <NotFound title="Page not found" action={<Link to="/settings/ai/providers/new">Add provider</Link>}>
      This link names an AI provider that isn’t available.
    </NotFound>
  ),
  component: lazyPage(aiPages, 'SetupProvider'),
});
const aiProvider = createRoute({
  getParentRoute: () => settings,
  path: '/ai/providers/$providerId',
  params: { parse: uuidParams('providerId') },
  component: lazyPage(aiPages, 'ProviderDetail'),
});
const aiProfiles = createRoute({ getParentRoute: () => settings, path: '/ai/profiles', component: lazyPage(aiPages, 'Profiles') });
const newAiProfile = createRoute({ getParentRoute: () => settings, path: '/ai/profiles/new', component: lazyPage(aiPages, 'NewProfile') });
const aiProfile = createRoute({
  getParentRoute: () => settings,
  path: '/ai/profiles/$profileId',
  params: { parse: uuidParams('profileId') },
  component: lazyPage(aiPages, 'ProfileDetail'),
});
const aiLimits = createRoute({ getParentRoute: () => settings, path: '/ai/limits', component: lazyPage(aiPages, 'Limits') });
// Integration settings; Slack returns an install, and Entra admin consent, to the tenant callbacks.
const integrationPages = () => import('../features/integrations/pages');
const integrations = createRoute({
  getParentRoute: () => settings,
  path: '/integrations',
  component: lazyPage(integrationPages, 'Integrations'),
});
const integration = createRoute({
  getParentRoute: () => settings,
  path: '/integrations/$integrationId',
  params: { parse: uuidParams('integrationId') },
  component: lazyPage(integrationPages, 'Integration'),
});
const newIntegration = createRoute({
  getParentRoute: () => settings,
  path: '/integrations/new',
  component: lazyPage(integrationPages, 'NewIntegration'),
});
const newSlackApp = createRoute({
  getParentRoute: () => settings,
  path: '/integrations/slack/apps/new',
  component: lazyPage(integrationPages, 'NewSlackApp'),
});
const slackApp = createRoute({
  getParentRoute: () => settings,
  path: '/integrations/slack/apps/$appId',
  params: { parse: uuidParams('appId') },
  component: lazyPage(integrationPages, 'SlackApp'),
});
const installSlackApp = createRoute({
  getParentRoute: () => settings,
  path: '/integrations/slack/apps/$appId/install',
  params: { parse: uuidParams('appId') },
  component: lazyPage(integrationPages, 'InstallSlackApp'),
});
const installCallback = createRoute({
  getParentRoute: () => tenant,
  path: '/integrations/slack/install/callback',
  component: lazyPage(integrationPages, 'InstallCallback'),
});
const newTeamsApp = createRoute({
  getParentRoute: () => settings,
  path: '/integrations/teams/apps/new',
  component: lazyPage(integrationPages, 'NewTeamsApp'),
});
const teamsApp = createRoute({
  getParentRoute: () => settings,
  path: '/integrations/teams/apps/$appId',
  params: { parse: uuidParams('appId') },
  component: lazyPage(integrationPages, 'TeamsApp'),
});
const addToTeams = createRoute({
  getParentRoute: () => settings,
  path: '/integrations/teams/apps/$appId/install',
  params: { parse: uuidParams('appId') },
  component: lazyPage(integrationPages, 'AddToTeams'),
});
const teamsBinding = createRoute({
  getParentRoute: () => settings,
  path: '/integrations/teams/requests/$requestId',
  params: { parse: uuidParams('requestId') },
  component: lazyPage(integrationPages, 'TeamsBinding'),
});
const consentCallback = createRoute({
  getParentRoute: () => tenant,
  path: '/integrations/teams/consent/callback',
  component: lazyPage(integrationPages, 'ConsentCallback'),
});
const sourcePages = () => import('../features/sources/pages');
const sources = createRoute({ getParentRoute: () => settings, path: '/sources', component: lazyPage(sourcePages, 'Sources') });
const settingsRepositories = createRoute({
  getParentRoute: () => settings,
  path: '/repositories',
  validateSearch: directorySearch,
  staticData: { list: true },
  component: lazyPage(sourcePages, 'Repositories'),
});
// A repository's details for workspace administrators, reusing the shared page's tabs.
const repositoryDetailsPages = () => import('../features/repositories/administration/pages');
const repositoryDetails = createRoute({
  getParentRoute: () => settings,
  path: '/repositories/$repositoryId',
  params: { parse: decimalParams('repositoryId') },
  component: lazyPage(repositoryDetailsPages, 'RepositoryDetails'),
});
const repositoryDetailsViews = [
  createRoute({
    getParentRoute: () => repositoryDetails,
    path: '/',
    component: lazyPage(repositoryDetailsPages, 'RepositoryDetailsOverview'),
  }),
  createRoute({
    getParentRoute: () => repositoryDetails,
    path: '/processing',
    validateSearch: processingSearch,
    component: lazyPage(repositoryDetailsPages, 'RepositoryDetailsProcessing'),
  }),
  createRoute({
    getParentRoute: () => repositoryDetails,
    path: '/access',
    component: lazyPage(repositoryDetailsPages, 'RepositoryDetailsAccess'),
  }),
  createRoute({
    getParentRoute: () => repositoryDetails,
    path: '/settings',
    component: lazyPage(repositoryDetailsPages, 'RepositoryDetailsSettings'),
  }),
];
const newSource = createRoute({ getParentRoute: () => settings, path: '/sources/new', component: lazyPage(sourcePages, 'NewSource') });
const setupSource = createRoute({
  getParentRoute: () => settings,
  path: '/sources/new/$option',
  params: {
    parse: ({ option }: { option: string }) => {
      const known = oneOf(optionIds, option);
      if (!known) throw notFound();
      return { option: known };
    },
  },
  notFoundComponent: () => (
    <NotFound title="Page not found" action={<Link to="/settings/sources/new">Add connection</Link>}>
      This link names a connection type that isn’t available.
    </NotFound>
  ),
  component: lazyPage(sourcePages, 'Setup'),
});
const source = createRoute({
  getParentRoute: () => settings,
  path: '/sources/$connectionId',
  params: { parse: uuidParams('connectionId') },
  component: lazyPage(sourcePages, 'Source'),
});
const sourceViews = [
  createRoute({ getParentRoute: () => source, path: '/', component: lazyPage(sourcePages, 'SourceOverview') }),
  createRoute({
    getParentRoute: () => source,
    path: '/repositories',
    validateSearch: directorySearch,
    component: lazyPage(sourcePages, 'SourceRepositories'),
  }),
  createRoute({ getParentRoute: () => source, path: '/rules', component: lazyPage(sourcePages, 'SourceRules') }),
  createRoute({ getParentRoute: () => source, path: '/activity', component: lazyPage(sourcePages, 'SourceActivity') }),
  createRoute({ getParentRoute: () => source, path: '/settings', component: lazyPage(sourcePages, 'SourceSettings') }),
];
const newRule = createRoute({
  getParentRoute: () => settings,
  path: '/sources/$connectionId/rules/new',
  params: { parse: uuidParams('connectionId') },
  component: lazyPage(sourcePages, 'NewRule'),
});
const rule = createRoute({
  getParentRoute: () => settings,
  path: '/sources/$connectionId/rules/$ruleId',
  params: { parse: uuidParams('connectionId', 'ruleId') },
  component: lazyPage(sourcePages, 'Rule'),
});
// Saved contexts: the caller's under the account, the workspace's under settings.
const contextPages = () => import('../features/contexts/pages');
const workspaceContexts = createRoute({
  getParentRoute: () => settings,
  path: '/contexts',
  component: lazyPage(contextPages, 'WorkspaceContexts'),
});
const newWorkspaceContext = createRoute({
  getParentRoute: () => settings,
  path: '/contexts/new',
  component: lazyPage(contextPages, 'NewWorkspaceContext'),
});
const workspaceContext = createRoute({
  getParentRoute: () => settings,
  path: '/contexts/$contextId',
  params: { parse: uuidParams('contextId') },
  component: lazyPage(contextPages, 'WorkspaceContext'),
});
const accountContexts = createRoute({
  getParentRoute: () => tenant,
  path: '/account/contexts',
  component: lazyPage(contextPages, 'AccountContexts'),
});
const newAccountContext = createRoute({
  getParentRoute: () => tenant,
  path: '/account/contexts/new',
  component: lazyPage(contextPages, 'NewAccountContext'),
});
const accountContext = createRoute({
  getParentRoute: () => tenant,
  path: '/account/contexts/$contextId',
  params: { parse: uuidParams('contextId') },
  component: lazyPage(contextPages, 'AccountContext'),
});
const connectPages = () => import('../features/connect/ConnectPages');
const connect = createRoute({
  getParentRoute: () => tenant,
  path: '/connect',
  validateSearch: clientSearch,
  component: lazyPage(connectPages, 'ConnectHome'),
});
const connectMcp = createRoute({
  getParentRoute: () => tenant,
  path: '/connect/mcp',
  validateSearch: clientSearch,
  beforeLoad: connectMcpRedirect,
});
const connectCli = createRoute({ getParentRoute: () => tenant, path: '/connect/cli', component: lazyPage(connectPages, 'CliPage') });
const connectSdk = createRoute({ getParentRoute: () => tenant, path: '/connect/sdk', component: lazyPage(connectPages, 'SdkPage') });
const connections = createRoute({
  getParentRoute: () => tenant,
  path: '/account/connections',
  component: lazyPage(connectPages, 'ConnectionsPage'),
});
const apiKeys = createRoute({ getParentRoute: () => tenant, path: '/account/keys', beforeLoad: apiKeysRedirect });
// Linking an external chat account; the provider returns to the callback.
const linkPages = () => import('../features/integrations/LinkPages');
const linkRoutes = [
  createRoute({ getParentRoute: () => tenant, path: '/link/callback', component: lazyPage(linkPages, 'LinkCallbackPage') }),
  createRoute({
    getParentRoute: () => tenant,
    path: '/link/$requestId',
    params: { parse: uuidParams('requestId') },
    component: lazyPage(linkPages, 'LinkRequestPage'),
  }),
];
// The workspace's privacy and terms pages, which the Teams app package links to.
const policyPages = () => import('../features/integrations/PolicyPages');
const policyRoutes = [
  createRoute({ getParentRoute: () => tenant, path: '/privacy', component: lazyPage(policyPages, 'PrivacyPolicyPage') }),
  createRoute({ getParentRoute: () => tenant, path: '/terms', component: lazyPage(policyPages, 'TermsOfUsePage') }),
];
const connectApi = createRoute({ getParentRoute: () => tenant, path: '/connect/api', component: lazyPage(connectPages, 'ApiPage') });
const codeSearch = createRoute({
  getParentRoute: () => tenant,
  path: '/search',
  validateSearch: searchParams,
  component: lazyPage(() => import('../features/search/SearchPage'), 'SearchPage'),
});

const securityPages = () => import('../features/security/pages');
const packagePages = () => import('../features/security/packages/pages');

// Security section.
const securityRoutes = [
  createRoute({ getParentRoute: () => tenant, path: '/security', component: lazyPage(securityPages, 'SecurityOverview') }),
  createRoute({
    getParentRoute: () => tenant,
    path: '/security/findings',
    validateSearch: findingsSearch,
    component: lazyPage(securityPages, 'FindingsQueue'),
  }),
  createRoute({
    getParentRoute: () => tenant,
    path: '/security/findings/$repositoryId/$findingId',
    params: { parse: decimalParams('repositoryId', 'findingId') },
    validateSearch: detailSearch,
    component: lazyPage(securityPages, 'FindingPage'),
  }),
  createRoute({
    getParentRoute: () => tenant,
    path: '/security/advisories',
    validateSearch: advisoriesSearch,
    component: lazyPage(securityPages, 'AdvisoryDirectory'),
  }),
  createRoute({
    getParentRoute: () => tenant,
    path: '/security/advisories/$advisoryId',
    component: lazyPage(securityPages, 'AdvisoryPage'),
  }),
  createRoute({
    getParentRoute: () => tenant,
    path: '/security/packages',
    validateSearch: packagesSearch,
    component: lazyPage(packagePages, 'PackageDirectory'),
  }),
  createRoute({
    getParentRoute: () => tenant,
    path: '/security/packages/$packageId',
    validateSearch: packageSearch,
    component: lazyPage(packagePages, 'PackagePage'),
  }),
];

// Repositories and code.
const repositoryRoutes = [
  createRoute({
    getParentRoute: () => tenant,
    path: '/repositories',
    validateSearch: directorySearch,
    component: lazyPage(() => import('../features/repositories/DirectoryPage'), 'DirectoryPage'),
  }),
];
const repositoryPages = () => import('../features/repositories/repository/RepositoryLayout');
// The `repository` param is the name a readable address holds, or an ID permalink (features/repositories/address.ts).
const repository = createRoute({
  getParentRoute: () => tenant,
  path: '/repositories/$repository',
  component: lazyPage(repositoryPages, 'RepositoryLayout'),
});
const repositoryPageRoutes = [
  createRoute({
    getParentRoute: () => repository,
    path: '/',
    component: lazyPage(() => import('../features/repositories/repository/OverviewPage'), 'OverviewPage'),
  }),
  createRoute({
    getParentRoute: () => repository,
    path: '/code/$',
    validateSearch: codeBrowserSearch,
    component: lazyPage(() => import('../features/repositories/code/CodePage'), 'CodePage'),
  }),
  createRoute({
    getParentRoute: () => repository,
    path: '/dependencies',
    validateSearch: dependenciesSearch,
    component: lazyPage(() => import('../features/repositories/dependencies/DependenciesPage'), 'DependenciesPage'),
  }),
  createRoute({
    getParentRoute: () => repository,
    path: '/security',
    validateSearch: findingsSearch,
    component: lazyPage(() => import('../features/repositories/repository/SecurityPage'), 'SecurityPage'),
  }),
  createRoute({
    getParentRoute: () => repository,
    path: '/processing',
    validateSearch: processingSearch,
    component: lazyPage(() => import('../features/repositories/repository/ProcessingPage'), 'ProcessingPage'),
  }),
  createRoute({
    getParentRoute: () => repository,
    path: '/access',
    component: lazyPage(() => import('../features/repositories/repository/AccessPage'), 'AccessPage'),
  }),
  createRoute({
    getParentRoute: () => repository,
    path: '/settings',
    component: lazyPage(() => import('../features/repositories/repository/SettingsPage'), 'SettingsPage'),
  }),
];

// The fixture-backed component gallery.
const previewRoutes = [
  createRoute({
    getParentRoute: () => tenant,
    path: '/design',
    component: lazyPage(() => import('../features/preview/Gallery'), 'Gallery'),
  }),
];

/** The scope of the Settings routes' loaders: the scope of the Settings part, if any. */
function settingsScope({ context }: { context: RouterContext }) {
  const part = context.parts.settings?.(context.security);
  return part ? { scope: part.scope } : {};
}
/** The Settings pages in the scope and frame of the Settings part, if any. */
function SettingsFrame({ children }: { children: ReactNode }) {
  const context = root.useRouteContext();
  const part = context.parts.settings?.(context.security);
  return part ? (
    <InScope scope={part.scope}>
      <part.Frame>{children}</part.Frame>
    </InScope>
  ) : (
    children
  );
}
/** A thread: the page of the thread part in its scope when that part holds the thread, otherwise the workspace's thread page. */
function ThreadRoute() {
  const { threadId } = useParams({ from: '/workspace/threads/$threadId' });
  const context = root.useRouteContext();
  const part = context.parts.thread?.(context.security, threadId);
  return part ? (
    <InScope scope={part.scope}>
      <part.Page />
    </InScope>
  ) : (
    <ThreadPage />
  );
}
/** A trace: in the scope of the run part when that part holds the run, otherwise in the workspace's. */
function TraceRoute() {
  const { runId } = useParams({ from: '/workspace/traces/$runId' });
  const context = root.useRouteContext();
  const part = context.parts.run?.(context.security, runId);
  return part ? (
    <InScope scope={part.scope}>
      <TracePage />
    </InScope>
  ) : (
    <TracePage />
  );
}
/** Provides a scope and its cache to the page within. */
function InScope({ scope, children }: { scope: SecurityScope; children: ReactNode }) {
  return (
    <ScopeContext.Provider value={scope}>
      <QueryClientProvider client={scope.queries}>{children}</QueryClientProvider>
    </ScopeContext.Provider>
  );
}
/**
 * A lazily loaded page. A page that cannot be loaded because Corfedo cannot be reached fails as a lost connection, which the page
 * shows with Try again; only a page missing while Corfedo answers (a newer deployment) reloads the application.
 */
function lazyPage<T extends Record<string, unknown>, TKey extends keyof T>(importer: () => Promise<T>, exportName: TKey) {
  const page = lazyRouteComponent<T, TKey>(
    () =>
      importer().catch(async (error) => {
        if (await connectivity.verify()) throw error;
        throw new NetworkError(false);
      }),
    exportName,
  );
  pages.push(page);
  return page;
}
// How long the preload waits for the open page's reads; a page that keeps reading (a running answer) does not hold it back longer.
const preloadWaitLimit = 10_000;
let preloadStarted = false;
/**
 * Loads the code of every page once the open page has loaded its data and the browser is idle, so a page opens while Corfedo cannot be
 * reached and its data waits for the connection. It also starts the shared render worker with its document formatter, so a first README or
 * Markdown file is formatted without waiting for that code. Libraries that pages load on demand (diagrams, code languages) are not included. It is
 * skipped when the browser asks to save data or the connection is very slow. A page whose code fails to load here loads again when it is
 * opened.
 */
export function preloadPages(reading: () => boolean) {
  const connection = (navigator as Navigator & { connection?: { saveData?: boolean; effectiveType?: string } }).connection;
  if (preloadStarted || connection?.saveData || connection?.effectiveType === 'slow-2g' || connection?.effectiveType === '2g') return;
  preloadStarted = true;
  const idle = window.requestIdleCallback ?? ((callback: () => void) => window.setTimeout(callback, 1_000));
  const started = Date.now();
  const attempt = () =>
    idle(() => {
      if (reading() && Date.now() - started < preloadWaitLimit) {
        window.setTimeout(attempt, 500);
        return;
      }
      for (const page of pages) void page.preload?.();
      renderPool.preload();
    });
  if (document.readyState === 'complete') attempt();
  else window.addEventListener('load', attempt, { once: true });
}
/** Try again for a failed page, which loads it again, its code included; a page that failed because Corfedo could not be reached also loads again once it can. */
function usePageRetry(error: unknown) {
  const router = useRouter();
  const connection = useConnection().state;
  const lost = useRef(connection !== 'online');
  useEffect(() => {
    if (connection !== 'online') {
      lost.current = true;
      return;
    }
    if (lost.current && error instanceof NetworkError) void router.invalidate();
    lost.current = false;
  }, [connection, error, router]);
  return () => void router.invalidate();
}
const unreachable = (error: unknown) => error instanceof NetworkError && !error.unconfirmed;
/** A page that cannot load because Corfedo cannot be reached: a calm state, since the connection banner already says why. */
function UnreachablePage({ retry }: { retry: () => void }) {
  return (
    <>
      <PageTitle title="This page can’t load right now">It opens when Corfedo can be reached again.</PageTitle>
      <Button type="button" variant="outline" size="sm" onClick={retry}>
        <RotateCwIcon />
        Try again
      </Button>
    </>
  );
}
/** A page that failed, shown in place of the page inside its layouts, so the navigation stays. */
function PageError({ error }: { error: unknown }) {
  const retry = usePageRetry(error);
  return <Page>{unreachable(error) ? <UnreachablePage retry={retry} /> : <Failure error={error} retry={retry} />}</Page>;
}
/** A failure of the application's layout itself, shown without it. */
function RootError({ error }: { error: unknown }) {
  const retry = usePageRetry(error);
  return (
    <RootPage>
      <ConnectionBanner />
      {unreachable(error) ? (
        <UnreachablePage retry={retry} />
      ) : (
        <>
          <Failure error={error} retry={retry} />
          <Button asChild variant="outline">
            <a href="/">Return home</a>
          </Button>
        </>
      )}
    </RootPage>
  );
}
function Page({ children }: { children: ReactNode }) {
  return <div className="mx-auto w-full max-w-5xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6">{children}</div>;
}
/** The not-found page of an address no route matches, or whose route rejects its parameters and has no not-found page of its own. */
function PageNotFound() {
  return (
    <NotFound title="Page not found" action={<Link to="/">Go home</Link>}>
      This page doesn’t exist in this workspace, or you don’t have access to it.
    </NotFound>
  );
}
/** A page the root renders in place of every layout (errors); it provides the main landmark the layouts otherwise do. */
function RootPage({ children }: { children: ReactNode }) {
  return (
    <main id="main" tabIndex={-1} className="outline-none">
      <Page>{children}</Page>
    </main>
  );
}
function StandaloneLayout() {
  const context = root.useRouteContext();
  return (
    <div className="min-h-dvh bg-background">
      <header className="flex h-12 items-center justify-between border-b px-6 max-sm:px-4">
        <Link to="/" aria-label="Corfedo home">
          <Brand className="h-6 w-auto" />
        </Link>
        <Button
          variant="ghost"
          onClick={() => {
            void context.logout();
          }}
        >
          Sign out
        </Button>
      </header>
      <div className="mx-auto grid max-w-2xl gap-8 px-6 py-10 max-sm:px-4">
        <main id="main" tabIndex={-1} className="outline-none">
          <Outlet />
        </main>
        <nav aria-label="Workspace" className="grid gap-2">
          <h2 className="text-sm font-medium text-muted-foreground">Your workspaces</h2>
          {context.session.workspaces.length === 0 && <p className="text-muted-foreground">No active memberships yet.</p>}
          <ul className="surface-group divide-y divide-hairline overflow-hidden empty:hidden">
            {context.session.workspaces.map((item) => (
              <li key={item.tenantId}>
                <a
                  href={item.origin}
                  className="flex h-10 items-center px-4 font-medium transition-colors duration-150 ease-out hover:bg-accent focus-visible:-outline-offset-2"
                >
                  {item.name}
                </a>
              </li>
            ))}
          </ul>
          <div className="flex flex-wrap gap-2">
            {context.session.finderOrigin && (
              <Button asChild variant="outline">
                <a href={context.session.finderOrigin}>Other workspace…</a>
              </Button>
            )}
          </div>
        </nav>
      </div>
    </div>
  );
}
function TenantLayout() {
  const scope = useSecurityScope();
  const context = root.useRouteContext();
  const [collapsed, setCollapsed] = usePreference(preferenceKey('sidebar-collapsed'));
  const sidebar = usePanelWidth('sidebar', sidebarBounds);
  const settings = context.parts.settings?.(context.security);
  const Banner = context.parts.banner;
  const [palette, setPalette] = useState(false);
  if (scope.tenant?.tenantId !== context.session.tenantId || scope.signal.aborted)
    return (
      <Page>
        <Loading>Loading workspace…</Loading>
      </Page>
    );
  return (
    <AskScope>
      <SidebarProvider
        open={collapsed !== 'true'}
        onOpenChange={(open) => setCollapsed(open ? null : 'true')}
        style={{ '--sidebar-width': `${sidebar.width}px` } as CSSProperties}
      >
        <AppSidebar
          session={context.session}
          settings={settings ?? { scope }}
          section={context.parts.sidebar}
          palette={palette}
          onPalette={setPalette}
          logout={() => {
            void context.logout();
          }}
        />
        {/* The shell owns the window height: the mobile header and the banner are rows above the page, which fills the rest. The mobile
            header opens the palette, since the sidebar's search is inside its drawer there. */}
        <SidebarInset className="h-dvh min-w-0 overflow-hidden md:h-[calc(100dvh-1.5rem)]">
          <div className="flex h-12 shrink-0 items-center gap-2 px-3 md:hidden">
            <SidebarTrigger />
            <Brand className="h-6 w-auto" />
            <Button variant="ghost" size="icon-sm" className="ml-auto" aria-label="Search or jump to" onClick={() => setPalette(true)}>
              <SearchIcon />
            </Button>
          </div>
          {Banner && <Banner />}
          <PageFrame>
            <Outlet />
          </PageFrame>
        </SidebarInset>
      </SidebarProvider>
    </AskScope>
  );
}
function Shell() {
  const context = root.useRouteContext();
  const scope = useSyncExternalStore(context.security.subscribe, context.security.snapshot);
  const location = useRouterState({ select: (state) => state.location.pathname });
  // A new page moves focus to its heading; the router owns the scroll position (reset, kept or restored), so focus does not scroll.
  useEffect(() => {
    document.querySelector<HTMLElement>('#main h1')?.focus({ preventScroll: true });
  }, [location]);
  return (
    <ScopeContext.Provider value={scope}>
      <QueryClientProvider client={scope.queries} key={JSON.stringify(scope.key)}>
        <TooltipProvider delayDuration={300}>
          <a
            className="fixed -top-20 left-4 z-50 rounded-md bg-primary px-3 py-1.5 font-medium text-primary-foreground focus:top-4"
            href="#main"
          >
            Skip to content
          </a>
          <ConnectionBanner />
          <div key={JSON.stringify(scope.key)} className="contents">
            <Outlet />
          </div>
        </TooltipProvider>
      </QueryClientProvider>
    </ScopeContext.Provider>
  );
}
const routeTree = root.addChildren([
  standalone.addChildren([welcome]),
  tenant.addChildren([
    landing,
    settings.addChildren([
      settingsIndex,
      workspace,
      clientAccess,
      networkAccess,
      auditLog,
      privacy,
      members,
      member,
      groups,
      group,
      addGroupMembers,
      addGroupRepositories,
      serviceAccounts,
      newServiceAccount,
      serviceAccount,
      signIn,
      newSignIn,
      setupSignIn,
      signInConnection,
      signInProvisioning,
      sources,
      workspaceContexts,
      newWorkspaceContext,
      workspaceContext,
      repositoryDetails.addChildren(repositoryDetailsViews),
      newSource,
      setupSource,
      source.addChildren(sourceViews),
      newRule,
      rule,
      aiProviders,
      newAiProvider,
      setupAiProvider,
      aiProvider,
      aiProfiles,
      newAiProfile,
      aiProfile,
      aiLimits,
      integrations,
      integration,
      newIntegration,
      newSlackApp,
      slackApp,
      installSlackApp,
      newTeamsApp,
      teamsApp,
      addToTeams,
      teamsBinding,
      settingsRepositories,
    ]),
    connect,
    connectMcp,
    connectCli,
    connectSdk,
    connectApi,
    connections,
    apiKeys,
    accountContexts,
    newAccountContext,
    accountContext,
    ...linkRoutes,
    ...policyRoutes,
    installCallback,
    consentCallback,
    codeSearch,
    ...securityRoutes,
    ...repositoryRoutes,
    repository.addChildren(repositoryPageRoutes),
    ...conversationRoutes,
    ...runRoutes,
    agentRuns,
    agentRunTrace,
    ...previewRoutes,
    unknownPage,
  ]),
]);
export function appRouter(context: RouterContext) {
  return createRouter({
    routeTree,
    context,
    ...searchSerialization,
    rewrite: repositoryRewrite,
    defaultPreload: false,
    defaultErrorComponent: PageError,
    defaultNotFoundComponent: PageNotFound,
    defaultPendingMs: 0,
    defaultPendingMinMs: 0,
    scrollToTopSelectors: ['#main'],
  });
}
export type AppRouter = ReturnType<typeof appRouter>;
declare module '@tanstack/react-router' {
  interface Register {
    router: AppRouter;
  }
  // `list` marks a settings page whose main content is a searchable or paged list: it has the table width rather than the settings frame's.
  interface StaticDataRouteOption {
    list?: boolean;
  }
  // Handoffs (`ask`, `groupDeleted`, `sourceDeleted`, `repositoryDeleted`) are taken once through `useHandoff`. `searchPage`, the number of the search
  // results page, and `previewTrail`, the items the preview's Back returns to, describe the entry and stay.
  interface HistoryState extends Handoffs {
    searchPage?: number;
    previewTrail?: PreviewEntry[];
  }
}
