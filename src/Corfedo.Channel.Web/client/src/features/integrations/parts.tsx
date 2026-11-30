import type { ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import {
  browserStartSlackInstall,
  type BrowserIntegrationProvider,
  type BrowserIntegrationSelectionMode,
  type BrowserSlackInstallSettings,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { BrandMark } from '../../components/corfedo/brand/BrandMark';
import { providerMarks } from './providers/names';
import { LinkTile, linkTileGrid } from '../../components/corfedo/LinkTile';
import { RadioOptions } from '../../components/corfedo/RadioOptions';
import { MultiSelect, useRepositorySource, type Choice } from '../access/Selection';
import { Field } from '../connect/ApiKeyForm';
import { setupStep, type Label, type SetupStep } from './integrations';
import { providerOrder, providers, type ProviderApp } from './providers';
import { integrationsQuery, useProviderApps } from './queries';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';
import { cn } from '@/lib/utils';

/** A status as a badge with its icon. */
export function StateBadge({ state }: { state: Label }) {
  const Icon = state.icon;
  return (
    <Badge variant={state.tone}>
      {Icon && <Icon className={cn(state.spin && 'motion-safe:animate-spin')} aria-hidden="true" />}
      {state.label}
    </Badge>
  );
}

/** A page a provider returns the browser to, outside settings: a narrow centred column. */
export function CallbackLayout({ children }: { children: ReactNode }) {
  return <div className="mx-auto grid w-full max-w-xl gap-6 px-6 py-10 max-sm:px-4 [&>header]:mb-0">{children}</div>;
}

export function SlackIcon({ className = 'size-6' }: { className?: string }) {
  return <BrandMark mark="slack" className={className} />;
}

export function TeamsIcon({ className = 'size-6' }: { className?: string }) {
  return <BrandMark mark="microsoft-teams" className={className} />;
}

export function ProviderIcon({ provider, className }: { provider: BrowserIntegrationProvider; className?: string }) {
  return <BrandMark mark={providerMarks[provider]} className={className} />;
}

/**
 * Where each provider's setup stands (`setupStep`), once its apps and the workspace's integrations, which say which apps are in use, are
 * known.
 */
function useSetupSteps(): (provider: BrowserIntegrationProvider) => SetupStep | undefined {
  const scope = useSecurityScope();
  const apps = useProviderApps();
  const integrations = useQuery(integrationsQuery(scope)).data?.installations;
  return (provider) => {
    const known = apps[provider].data;
    return known && integrations ? setupStep(known, providers[provider], integrations) : undefined;
  };
}

/**
 * One tile per provider, each continuing that provider's setup where it stands (`setupStep`): adding an app that can be added, finishing an
 * own app's setup, or setting up an app. The tiles appear once the apps and the integrations are known.
 */
export function IntegrationOptionTiles() {
  const next = useSetupSteps();
  return (
    <nav aria-label="Available integrations">
      <ul className={linkTileGrid}>
        {providerOrder.map((provider) => (
          <li key={provider} className="grid">
            <SetupTile provider={provider} next={next(provider)} />
          </li>
        ))}
      </ul>
    </nav>
  );
}

function SetupTile({ provider, next }: { provider: BrowserIntegrationProvider; next: SetupStep | undefined }) {
  const ui = providers[provider];
  const tile = { icon: <ProviderIcon provider={provider} />, title: ui.name, line: ui.line };
  if (!next)
    return (
      <div aria-busy="true" className="rounded-lg border bg-card p-3 text-muted-foreground">
        {ui.name}
      </div>
    );
  return next.step === 'new' ? (
    <LinkTile to={ui.routes.newApp} {...tile} />
  ) : (
    <LinkTile to={next.step === 'add' ? ui.routes.add : ui.routes.app} params={{ appId: next.appId }} {...tile} />
  );
}

/** A link that continues a provider's setup where it stands, as the tiles do, once that is known; `children` is its label. */
export function SetupLink({ provider, children }: { provider: BrowserIntegrationProvider; children: ReactNode }) {
  const ui = providers[provider];
  const next = useSetupSteps()(provider);
  if (!next) return null;
  return (
    <Button asChild variant="outline" className="border-current bg-transparent">
      {next.step === 'new' ? (
        <Link to={ui.routes.newApp}>{children}</Link>
      ) : (
        <Link to={next.step === 'add' ? ui.routes.add : ui.routes.app} params={{ appId: next.appId }}>
          {children}
        </Link>
      )}
    </Button>
  );
}

/**
 * The app an add page adds: with several ready apps a choice whose change opens the chosen app's add page, otherwise the app's name.
 * `children` is the page's paragraph under it, which says when another app is needed.
 */
export function AppChoice({
  id,
  appId,
  apps,
  onChoose,
  children,
}: {
  id: string;
  appId: string;
  apps: readonly ProviderApp[];
  onChoose: (appId: string) => void;
  children?: ReactNode;
}) {
  const name = apps.find((app) => app.appId === appId)?.name;
  if (apps.length <= 1)
    return (
      <div className="grid gap-1.5">
        <span className="text-sm leading-none font-medium">App</span>
        <span>{name}</span>
        {children && <p className="max-w-xl text-muted-foreground">{children}</p>}
      </div>
    );
  return (
    <Field id={id} label="App" hint={children}>
      <NativeSelect
        id={id}
        value={appId}
        className="max-w-[20rem]"
        aria-describedby={children ? `${id}-hint` : undefined}
        onChange={(event) => onChoose(event.target.value)}
      >
        {apps.map((app) => (
          <NativeSelectOption key={app.appId} value={app.appId}>
            {app.name}
          </NativeSelectOption>
        ))}
      </NativeSelect>
    </Field>
  );
}

/** Starts an install of an app, or reconnects an installation; the browser continues at Slack, which returns to the install callback. */
export function useInstall() {
  const scope = useSecurityScope();
  return useMutation({
    mutationFn: ({ appId, settings, installationId }: { appId: string; settings?: BrowserSlackInstallSettings; installationId?: string }) =>
      scope.run((signal) =>
        responseData(
          browserStartSlackInstall({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { appId },
            body: { settings, installationId },
          }),
        ),
      ),
    onSuccess: (result) => window.location.assign(result.authorizationUrl),
  });
}

/**
 * All repositories, or the chosen ones, picked under that option; `kept` counts selected repositories the caller cannot see, which stay
 * selected.
 */
export function RepositoryChoice({
  mode,
  onMode,
  chosen,
  onChosen,
  kept = 0,
}: {
  mode: BrowserIntegrationSelectionMode;
  onMode: (mode: BrowserIntegrationSelectionMode) => void;
  chosen: Choice[];
  onChosen: (chosen: Choice[]) => void;
  kept?: number;
}) {
  const source = useRepositorySource();
  return (
    <RadioOptions
      label="Repositories"
      value={mode}
      onValueChange={onMode}
      options={[
        { value: 'All', title: 'All repositories', line: 'Including repositories added later.' },
        {
          value: 'Only',
          title: 'Selected repositories',
          content: (
            <>
              <MultiSelect label="Repositories" source={source} value={chosen} onChange={onChosen} />
              {kept > 0 && (
                <p className="text-muted-foreground">
                  {kept === 1
                    ? 'One more repository you cannot see stays selected.'
                    : `${kept} more repositories you cannot see stay selected.`}
                </p>
              )}
            </>
          ),
        },
      ]}
    />
  );
}
