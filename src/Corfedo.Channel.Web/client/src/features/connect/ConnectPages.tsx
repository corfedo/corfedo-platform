import { useState, type ReactNode } from 'react';
import { Link, useNavigate, useSearch } from '@tanstack/react-router';
import { useQuery } from '@tanstack/react-query';
import { BanIcon, BracesIcon, ExternalLinkIcon, KeyRoundIcon, MessagesSquareIcon, PackageIcon, TerminalIcon } from 'lucide-react';
import { Callout, Failure, Loading, PageTitle } from '../../components/Primitives';
import { useSecurityScope } from '../../app/context';
import { tenantQuery } from '../access/queries';
import { ChannelLink, ChannelList } from '../../components/corfedo/ChannelList';
import { SelectableTiles } from '../../components/corfedo/SelectableTiles';
import { SegmentedControl } from '../../components/corfedo/SegmentedControl';
import { CodeSnippet, CopyButton } from '../../components/corfedo/CodeSnippet';
import { SetupStep } from '../../components/corfedo/SetupSteps';
import { preferenceKey, usePreference } from '../../app/preferences';
import { admittedClients, mcpConfigurations, resolveMcpClient, type McpClient, type McpConfiguration } from './channels';
import { CreateApiKeyAction, CreateApiKeyPanel, useKeyCreation, type KeyCreation } from './CreateApiKey';
import { installation } from './installation';
import { clientAccessQuery } from './queries';
import { useSetupPrompt } from './SetupPromptPill';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';

export { ConnectionsPage } from './ConnectionsPage';

function ConnectPage({
  title,
  summary,
  actions,
  children,
}: {
  title: string;
  summary: ReactNode;
  actions?: ReactNode;
  children: ReactNode;
}) {
  return (
    <div className="mx-auto w-full max-w-3xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6">
      <PageTitle
        title={title}
        page={`${title} · Connect`}
        actions={actions}
        trail={
          <Link to="/connect" className="hover:text-foreground hover:underline">
            Connect
          </Link>
        }
      >
        {summary}
      </PageTitle>
      <div className="grid gap-8">{children}</div>
    </div>
  );
}

function ManageConnectionsLink() {
  return (
    <Button asChild variant="ghost">
      <Link to="/account/connections">Manage connections</Link>
    </Button>
  );
}

function DocsLink({ path, children }: { path: string; children: ReactNode }) {
  return (
    <a className="w-fit font-medium link" href={`${installation.docsUrl}/${path}`} target="_blank" rel="noreferrer">
      {children}
    </a>
  );
}

const apiOffText = 'SDK and HTTP API access is not available to you in this workspace. Ask a workspace administrator for access.';

/** The page's "Create API key" action, replaced by a statement when the workspace's client policy turns the API off. */
function ApiKeyAction({ creation }: { creation: KeyCreation }) {
  const access = useQuery(clientAccessQuery(useSecurityScope()));
  return access.data?.apiEnabled === false ? <Callout tone="warning">{apiOffText}</Callout> : <CreateApiKeyAction creation={creation} />;
}

const skillCommand = 'npx skills add corfedo/corfedo-agents --skill corfedo';
const skillRun = 'Run the command in your project, then start a new session of your agent.';

/** The command that adds the corfedo skill to the reader's coding agent, with the guide for agents without Node.js. */
function SkillSetup() {
  return (
    <>
      <CodeSnippet title="Terminal" code={skillCommand} language="shell" />
      <DocsLink path="connect/mcp/skill/">Add the skill without Node.js →</DocsLink>
    </>
  );
}

const tryPrompt = 'Use Corfedo to find where DiscountPolicy.Evaluate is called.';

/** Names joined for a sentence: "A", "A or B", "A, B or C". */
const either = (names: string[]) => (names.length < 2 ? names.join('') : `${names.slice(0, -1).join(', ')} or ${names[names.length - 1]}`);

/**
 * Connect, organized by the developer's coding agent: the setup prompt, tiles for the clients the workspace admits with the selected
 * client's steps, and the other channels. The page cannot observe the reader's machine, so it shows no connection status.
 */
export function ConnectHome() {
  const scope = useSecurityScope();
  const search = useSearch({ from: '/workspace/connect' });
  const navigate = useNavigate();
  const [remembered, remember] = usePreference(preferenceKey('mcp-client'));
  const access = useQuery(clientAccessQuery(scope));
  const admitted = access.data ? admittedClients(access.data) : [];
  const client = resolveMcpClient(admitted, search.client, remembered);
  const choose = (next: McpClient) => {
    remember(next);
    void navigate({ to: '/connect', search: { client: next }, replace: true, resetScroll: false });
  };
  const configurations = client ? mcpConfigurations(client, installation.mcpUrl) : [];
  const [setupLabel, setSetupLabel] = useState<string>();
  const configuration = configurations.find((item) => item.label === setupLabel) ?? configurations[0];
  const prompt = useSetupPrompt();
  const covered = either(admitted.filter((item) => item.prompt).map((item) => item.label));
  const apiOff = access.data?.apiEnabled === false;
  const integrations = useQuery(tenantQuery(scope)).data?.permissions.includes('IntegrationsRead') ?? false;
  return (
    <div className="mx-auto w-full max-w-5xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6">
      <PageTitle
        title="Connect"
        actions={
          <Button asChild variant="ghost">
            <a href={installation.docsUrl} target="_blank" rel="noreferrer">
              Documentation
              <ExternalLinkIcon />
            </a>
          </Button>
        }
      >
        Use Corfedo from your coding agent, terminal, apps and pipelines.
      </PageTitle>
      <div className="grid gap-8">
        {access.isPending ? (
          <Loading>Loading coding agents…</Loading>
        ) : access.isError ? (
          <Failure error={access.error} retry={() => void access.refetch()} />
        ) : !client ? (
          <Callout tone="warning">
            {access.data.mcpEnabled
              ? 'This workspace doesn’t allow any coding agents yet. Ask a workspace administrator to allow one.'
              : 'Coding agent access is not available to you in this workspace. Ask a workspace administrator for access.'}
          </Callout>
        ) : (
          <>
            {prompt && (
              <section
                aria-labelledby="connect-prompt"
                className="flex flex-wrap items-center gap-x-4 gap-y-2 rounded-lg border bg-card py-3 pr-3 pl-4"
              >
                <div className="grid min-w-0 flex-1 basis-64 gap-0.5">
                  <h2 id="connect-prompt" className="font-semibold">
                    Let your agent set itself up
                  </h2>
                  <p className="text-muted-foreground">Paste the prompt into {covered || 'your coding agent'}.</p>
                </div>
                <CopyButton text={prompt} label="Copy setup prompt" variant="outline" className="text-foreground" />
              </section>
            )}
            <section aria-labelledby="connect-agents" className="grid gap-3">
              <h2 id="connect-agents" className="text-base font-semibold">
                Coding agents
              </h2>
              <SelectableTiles label="Client" options={admitted} value={client} onValueChange={choose} />
            </section>
          </>
        )}
        <div className={cn('grid gap-8 lg:items-start', configuration && 'lg:grid-cols-[minmax(0,1fr)_22rem]')}>
          {configuration && (
            <div className="grid min-w-0 gap-8">
              {configurations.length > 1 && (
                <SegmentedControl
                  label="Setup"
                  options={configurations.map((item) => ({ value: item.label, label: item.label }))}
                  value={configuration.label}
                  onValueChange={setSetupLabel}
                  className="w-fit"
                />
              )}
              <SetupStep number={1} title="Add Corfedo" description={configuration.where}>
                {configuration.install && <InstallButton install={configuration.install} />}
                <CodeSnippet title={configuration.title} code={configuration.code} language={configuration.language} />
              </SetupStep>
              <SetupStep number={2} title="Sign in" description={configuration.signIn}>
                {configuration.signInCommand && <CodeSnippet title="Terminal" code={configuration.signInCommand} language="shell" />}
              </SetupStep>
              <SetupStep number={3} title="Try it">
                <p className="flex flex-wrap items-center gap-x-2 text-muted-foreground">
                  Ask your coding agent: “{tryPrompt}”<CopyButton text={tryPrompt} />
                </p>
              </SetupStep>
              {configuration.skill && (
                <SetupStep
                  number={4}
                  title="Add the Corfedo skill (optional)"
                  description={`The skill teaches your coding agent when to use Corfedo and how to search with it. ${skillRun}`}
                >
                  <SkillSetup />
                </SetupStep>
              )}
              <DocsLink path="connect/mcp/">Other clients and troubleshooting →</DocsLink>
            </div>
          )}
          <section aria-labelledby="connect-other" className="grid gap-3">
            <h2 id="connect-other" className="text-base font-semibold">
              Other ways to connect
            </h2>
            <ChannelList label="Other ways to connect">
              <ChannelLink to="/connect/cli" icon={<TerminalIcon />} name="CLI" description="Terminal and CI" />
              <ChannelLink
                to="/connect/sdk"
                icon={<PackageIcon />}
                name="SDK"
                description="Your applications"
                badge={apiOff && <TurnedOffBadge />}
              />
              <ChannelLink
                to="/connect/api"
                icon={<BracesIcon />}
                name="HTTP API"
                description="Any language"
                badge={apiOff && <TurnedOffBadge />}
              />
              {integrations && (
                <ChannelLink
                  to="/settings/integrations"
                  icon={<MessagesSquareIcon />}
                  name="Slack and Microsoft Teams"
                  description="Ask from chat"
                />
              )}
              <ChannelLink to="/account/connections" icon={<KeyRoundIcon />} name="Manage connections" />
            </ChannelList>
            {apiOff && <Callout tone="warning">{apiOffText}</Callout>}
          </section>
        </div>
      </div>
    </div>
  );
}

/**
 * Opens the client with Corfedo filled in for the reader to confirm. App links (`cursor:`, `vscode:`, `kiro:`, `goose:`) open in place,
 * web links in a new tab.
 */
function InstallButton({ install }: { install: NonNullable<McpConfiguration['install']> }) {
  const web = install.href.startsWith('https:');
  return (
    <Button asChild className="w-fit">
      <a href={install.href} {...(web && { target: '_blank', rel: 'noreferrer' })}>
        {install.label}
        {web && <ExternalLinkIcon />}
      </a>
    </Button>
  );
}

function TurnedOffBadge() {
  return (
    <Badge variant="outline">
      <BanIcon aria-hidden="true" />
      Turned off
    </Badge>
  );
}

export function CliPage() {
  const creation = useKeyCreation();
  return (
    <ConnectPage title="CLI" summary="Search and read code from your terminal and scripts.">
      <DocsLink path="connect/cli/">Install the CLI and sign in →</DocsLink>
      <section aria-labelledby="cli-skill" className="grid gap-3">
        <h2 id="cli-skill" className="text-base font-semibold">
          Add the Corfedo skill
        </h2>
        <p className="max-w-[75ch] text-muted-foreground">
          With the CLI signed in, the skill teaches your coding agent when to use Corfedo and how to search with it. {skillRun}
        </p>
        <SkillSetup />
      </section>
      <section aria-labelledby="cli-ci" className="grid gap-3">
        <h2 id="cli-ci" className="text-base font-semibold">
          CI and automation
        </h2>
        <p className="text-muted-foreground">Pipelines sign in with an API key file instead of a browser.</p>
        <div className="flex flex-wrap items-center gap-2">
          <CreateApiKeyAction creation={creation} variant="outline" />
          <ManageConnectionsLink />
        </div>
        <CreateApiKeyPanel creation={creation} />
      </section>
    </ConnectPage>
  );
}

const sdks = [
  { name: '.NET', package: 'Corfedo.Client', guide: 'connect/sdks/dotnet/' },
  { name: 'Python', package: 'corfedo', guide: 'connect/sdks/python/' },
  { name: 'TypeScript', package: '@corfedo/client', guide: 'connect/sdks/typescript/' },
];

export function SdkPage() {
  const creation = useKeyCreation();
  return (
    <ConnectPage
      title="SDK"
      summary="SDKs authenticate with an API key file."
      actions={
        <>
          <ManageConnectionsLink />
          <ApiKeyAction creation={creation} />
        </>
      }
    >
      <CreateApiKeyPanel creation={creation} />
      <ul aria-label="SDKs" className="surface-group divide-y divide-hairline overflow-hidden">
        {sdks.map((sdk) => (
          <li key={sdk.name} className="flex min-h-12 flex-wrap items-center gap-x-3 gap-y-1 px-4 py-2">
            <span className="w-24 font-medium">{sdk.name}</span>
            <span className="min-w-0 flex-1 truncate font-mono text-code text-muted-foreground">{sdk.package}</span>
            <Button asChild variant="ghost" size="sm">
              <a href={`${installation.docsUrl}/${sdk.guide}`} target="_blank" rel="noreferrer">
                Open guide
                <ExternalLinkIcon />
              </a>
            </Button>
          </li>
        ))}
      </ul>
    </ConnectPage>
  );
}

export function ApiPage() {
  const creation = useKeyCreation();
  const values = [
    ['API base URL', installation.apiBaseUrl],
    ['Token issuer', installation.issuer],
    ['Audience', installation.audience],
  ];
  return (
    <ConnectPage
      title="HTTP API"
      summary="Call the HTTPS API from any language."
      actions={
        <>
          <ManageConnectionsLink />
          <ApiKeyAction creation={creation} />
        </>
      }
    >
      <CreateApiKeyPanel creation={creation} />
      <dl className="surface-group divide-y divide-hairline overflow-hidden">
        {values.map(([name, value]) => (
          <div key={name} className="flex min-h-10 flex-wrap items-center gap-x-3 py-1 pr-1 pl-4">
            <dt className="w-28 text-muted-foreground">{name}</dt>
            <dd className="min-w-0 flex-1 truncate font-mono text-code">{value}</dd>
            <CopyButton text={value} />
          </div>
        ))}
      </dl>
      <p className="text-muted-foreground">
        Requests use OAuth client credentials with your key file and DPoP-bound tokens. See the{' '}
        <a className="font-medium link" href={`${installation.docsUrl}/reference/api/`} target="_blank" rel="noreferrer">
          API reference
        </a>
        .
      </p>
    </ConnectPage>
  );
}
