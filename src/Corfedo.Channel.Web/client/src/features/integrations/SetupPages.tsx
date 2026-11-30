import { useEffect, useId, useRef, useState, type FormEvent } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate, useSearch } from '@tanstack/react-router';
import { Loader2Icon } from 'lucide-react';
import {
  browserCompleteSlackInstall,
  browserCreateSlackApp,
  type BrowserIntegrationSelectionMode,
  type BrowserSlackAppIngress,
  type BrowserSlackAppSummary,
} from '../../api/generated';
import { NetworkError, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { Callout, Failure, Loading, PageTitle, Status } from '../../components/Primitives';
import { BeforeYouStart, SetupPath, SetupStep } from '../../components/corfedo/SetupSteps';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { Field } from '../connect/ApiKeyForm';
import { profilesQuery } from '../conversations/data/queries';
import type { Choice } from '../access/Selection';
import { useAppUse } from './AppParts';
import { settingUp, setupPageSteps, setupPhases, slackReach } from './appSetup';
import { addableApps, installCallback, installFailure, installRefusal, type Message } from './integrations';
import { AppChoice, CallbackLayout, RepositoryChoice, SlackIcon, useInstall } from './parts';
import { slack } from './providers/slack';
import { integrationsQuery, refreshIntegrations, slackAppQuery, slackAppsQuery } from './queries';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';

const trail = (
  <Link to="/settings/integrations" className="hover:underline">
    Integrations
  </Link>
);
const readOnly = <p className="text-muted-foreground">Only integration administrators can set up Slack.</p>;

const ingressOptions: { value: BrowserSlackAppIngress; title: string; line: string }[] = [
  {
    value: 'Http',
    title: slackReach.Http,
    line: 'Slack sends requests to this workspace’s address, which must be reachable from the internet.',
  },
  { value: 'Socket', title: slackReach.Socket, line: 'Corfedo connects to Slack. No public address is needed.' },
];

/** What an administrator needs to set up a Slack app, on the setup page. */
const slackNeeds = ['Permission to create apps in your Slack workspace.'];

/**
 * `/settings/integrations/slack/apps/new`: what the setup needs, how Slack reaches Corfedo and the app's name; Continue creates the app and opens
 * its remaining steps.
 */
export function NewSlackAppPage() {
  const write = useWriteAction('IntegrationsWrite');
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const writable = offered(write);
  const id = useId();
  const [ingress, setIngress] = useState<BrowserSlackAppIngress>('Http');
  const [name, setName] = useState('Corfedo');
  const [attempted, setAttempted] = useState(false);
  const create = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(browserCreateSlackApp({ client: scope.client, signal, headers: scope.headers, body: { name: name.trim(), ingress } })),
      ),
    onSuccess: (app) => {
      refreshIntegrations(scope);
      void navigate({ to: '/settings/integrations/slack/apps/$appId', params: { appId: app.summary.appId }, replace: true });
    },
  });
  const missing = !name.trim();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    setAttempted(true);
    if (!missing) create.mutate();
  };
  const unconfirmed = create.error instanceof NetworkError && create.error.unconfirmed;
  return (
    <div className="max-w-3xl">
      <PageTitle title="Set up Slack" trail={trail} icon={<SlackIcon />}>
        People talk to Corfedo in Slack through an app you create there.
      </PageTitle>
      {writable && <SetupPath phases={setupPhases.Slack} current={0} />}
      {!writable ? (
        readOnly
      ) : (
        <form noValidate onSubmit={submit} aria-label="Set up Slack" aria-busy={create.isPending} className="grid gap-8">
          <BeforeYouStart items={slackNeeds} />
          <SetupStep number={1} title={setupPageSteps.Slack.reach}>
            <RadioGroup
              value={ingress}
              onValueChange={(value) => setIngress(value as BrowserSlackAppIngress)}
              aria-label="How Slack reaches Corfedo"
              className="gap-3"
            >
              {ingressOptions.map((option) => (
                <label key={option.value} className="flex cursor-pointer items-start gap-2.5">
                  <RadioGroupItem value={option.value} className="mt-0.5" />
                  <span className="grid gap-0.5">
                    <span className="font-medium">{option.title}</span>
                    <span className="text-muted-foreground">{option.line}</span>
                  </span>
                </label>
              ))}
            </RadioGroup>
          </SetupStep>
          <SetupStep number={2} title={setupPageSteps.Slack.name}>
            <Field
              id={`${id}-name`}
              label="Name"
              hint="Shown in Slack as the app people talk to."
              error={attempted && missing ? 'Enter a name.' : undefined}
            >
              <Input
                id={`${id}-name`}
                value={name}
                onChange={(event) => setName(event.target.value)}
                maxLength={35}
                autoComplete="off"
                className="max-w-[20rem]"
                aria-describedby={`${id}-name-hint`}
                aria-invalid={attempted && missing}
              />
            </Field>
          </SetupStep>
          <div className="grid gap-4">
            {unconfirmed ? (
              <Callout tone="warning" alert title="We could not confirm this change.">
                The app may have been saved. Check{' '}
                <Link to="/settings/integrations" className="link">
                  Integrations
                </Link>{' '}
                before trying again. Your entries are kept.
              </Callout>
            ) : (
              create.isError && <Failure className="my-0" error={create.error} title="The app was not saved" />
            )}
            <div className="flex flex-wrap gap-2">
              <WriteButton action={write} type="submit" disabled={create.isPending}>
                {create.isPending && <Loader2Icon className="animate-spin" aria-hidden="true" />}
                {create.isPending ? 'Saving…' : 'Continue'}
              </WriteButton>
              <Button asChild variant="outline">
                <Link to="/settings/integrations">Cancel</Link>
              </Button>
            </div>
          </div>
        </form>
      )}
    </div>
  );
}

/**
 * `/settings/integrations/slack/apps/:appId/install`: the profile and repositories a new integration starts with, then Slack. A Slack workspace
 * that already has the app keeps its own settings. With several apps that can be added, the App field opens another app's page. The line
 * under the app says when another app is needed and links to setting one up.
 */
export function InstallSlackAppPage({ appId }: { appId: string }) {
  const scope = useSecurityScope();
  const writable = offered(useWriteAction('IntegrationsWrite'));
  const app = useQuery(slackAppQuery(scope, appId));
  const apps = useQuery(slackAppsQuery(scope));
  const use = useAppUse(appId);
  const integrations = useQuery(integrationsQuery(scope));
  return (
    <div className="max-w-3xl">
      <PageTitle
        title="Add to a Slack workspace"
        page={app.data ? `Add ${app.data.summary.name} to a Slack workspace` : 'Add to a Slack workspace'}
        trail={trail}
        icon={<SlackIcon />}
      />
      {/* Adding an own app for the first time is the second phase of its setup. */}
      {writable && app.data?.summary.status === 'Ready' && settingUp(app.data.summary, use) && (
        <SetupPath phases={setupPhases.Slack} current={1} />
      )}
      {!writable ? (
        readOnly
      ) : app.isPending || integrations.isPending ? (
        <Loading>Loading Slack app…</Loading>
      ) : app.isError ? (
        <Failure error={app.error} retry={() => void app.refetch()} />
      ) : integrations.isError ? (
        <Failure error={integrations.error} retry={() => void integrations.refetch()} />
      ) : app.data.summary.status !== 'Ready' ? (
        <p className="text-muted-foreground">
          {app.data.summary.status === 'Disabled' ? 'This app is disabled. Enable it to add it.' : 'Finish this app’s setup to add it.'}{' '}
          <Link to="/settings/integrations/slack/apps/$appId" params={{ appId }} className="link">
            Open the app
          </Link>
        </p>
      ) : (
        <InstallForm
          appId={appId}
          apps={addableApps(apps.data?.apps ?? [], slack, integrations.data.installations)}
          provided={app.data.summary.kind === 'Deployment'}
        />
      )}
    </div>
  );
}

/** `apps` are the apps that can be added now; `provided` says the app is provided by Corfedo, not the workspace's own. */
function InstallForm({ appId, apps, provided }: { appId: string; apps: readonly BrowserSlackAppSummary[]; provided: boolean }) {
  const write = useWriteAction('IntegrationsWrite');
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const id = useId();
  const profiles = useQuery(profilesQuery(scope));
  const [profileId, setProfileId] = useState<string>();
  const [mode, setMode] = useState<BrowserIntegrationSelectionMode>('All');
  const [chosen, setChosen] = useState<Choice[]>([]);
  const [attempted, setAttempted] = useState(false);
  const install = useInstall();
  const busy = install.isPending || install.isSuccess;
  // The default profile is preselected; the administrator may choose another.
  const chosenProfile = profileId ?? profiles.data?.profiles.find((profile) => profile.isDefault)?.profileId ?? '';
  const missing = !chosenProfile ? 'profile' : mode === 'Only' && chosen.length === 0 ? 'repositories' : undefined;
  const submit = (event: FormEvent) => {
    event.preventDefault();
    setAttempted(true);
    if (!missing)
      install.mutate({
        appId,
        settings: { profileId: chosenProfile, selectionMode: mode, repositoryIds: mode === 'Only' ? chosen.map((x) => x.id) : [] },
      });
  };
  return (
    <form noValidate onSubmit={submit} aria-label="Add to a Slack workspace" aria-busy={busy} className="grid gap-8">
      <AppChoice
        id={`${id}-app`}
        appId={appId}
        apps={apps}
        onChoose={(chosen) =>
          void navigate({ to: '/settings/integrations/slack/apps/$appId/install', params: { appId: chosen }, replace: true })
        }
      >
        {provided ? (
          <>
            This app is provided by Corfedo. To use your own name and credentials,{' '}
            <Link to="/settings/integrations/slack/apps/new" className="link">
              set up your own app
            </Link>
            .
          </>
        ) : (
          <>
            People talk to this app in Slack. Most workspaces need one. To add a second assistant with its own name,{' '}
            <Link to="/settings/integrations/slack/apps/new" className="link">
              set up another app
            </Link>
            .
          </>
        )}
      </AppChoice>
      <SetupStep
        number={1}
        title="Choose the profile"
        description="Answers in Slack use its model, tools and instructions. Only people who may use it get answers."
      >
        {profiles.isError ? (
          <Failure className="my-0" error={profiles.error} retry={() => void profiles.refetch()} />
        ) : !profiles.data ? (
          <Loading>Loading profiles…</Loading>
        ) : profiles.data.profiles.length === 0 ? (
          <p className="text-muted-foreground">
            No profile yet.{' '}
            <Link to="/settings/ai/profiles/new" className="link">
              Create a profile
            </Link>{' '}
            first.
          </p>
        ) : (
          <Field id={`${id}-profile`} label="Profile" error={attempted && missing === 'profile' ? 'Choose a profile.' : undefined}>
            <NativeSelect
              id={`${id}-profile`}
              value={chosenProfile}
              onChange={(event) => setProfileId(event.target.value)}
              className="max-w-[20rem]"
              aria-invalid={attempted && missing === 'profile'}
            >
              {!chosenProfile && <NativeSelectOption value="">Choose a profile</NativeSelectOption>}
              {profiles.data.profiles.map((profile) => (
                <NativeSelectOption key={profile.profileId} value={profile.profileId}>
                  {profile.name}
                </NativeSelectOption>
              ))}
            </NativeSelect>
          </Field>
        )}
      </SetupStep>
      <SetupStep
        number={2}
        title="Choose the repositories"
        description="Answers in Slack read only these repositories, and only what the person who asks may read."
      >
        <RepositoryChoice mode={mode} onMode={setMode} chosen={chosen} onChosen={setChosen} />
        {attempted && missing === 'repositories' && <p className="text-danger">Choose at least one repository.</p>}
      </SetupStep>
      <SetupStep number={3} title="Choose the Slack workspace" description="Slack asks you to choose the workspace and allow the app.">
        {install.isError && <Failure className="my-0" error={install.error} title="Slack could not be opened" />}
        <div className="flex flex-wrap gap-2">
          <WriteButton action={write} type="submit" disabled={busy || profiles.data?.profiles.length === 0}>
            {busy && <Loader2Icon className="animate-spin" aria-hidden="true" />}
            {busy ? 'Opening Slack…' : 'Continue in Slack'}
          </WriteButton>
          <Button asChild variant="outline">
            <Link to="/settings/integrations">Cancel</Link>
          </Button>
        </div>
      </SetupStep>
    </form>
  );
}

function Outcome({ message, unconfirmed }: { message: Message; unconfirmed?: boolean }) {
  return (
    <CallbackLayout>
      <PageTitle title={message.title}>{unconfirmed ? <span className="text-warning">{message.detail}</span> : message.detail}</PageTitle>
      <Button asChild variant="outline" className="w-fit">
        <Link to="/settings/integrations">Open Integrations</Link>
      </Button>
    </CallbackLayout>
  );
}

/** `/integrations/slack/install/callback`: completes the install once; success opens the installation, which says where it was installed. */
export function InstallCallbackPage() {
  const callback = installCallback(useSearch({ strict: false }));
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const complete = useMutation({
    mutationFn: ({ pendingInstallId, code }: { pendingInstallId: string; code: string }) =>
      scope.run((signal) =>
        responseData(
          browserCompleteSlackInstall({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { pendingInstallId },
            body: { code },
          }),
        ),
      ),
    onSuccess: (result) => {
      refreshIntegrations(scope);
      if (result.outcome === 'Installed' && result.installationId)
        void navigate({
          to: '/settings/integrations/$integrationId',
          params: { integrationId: result.installationId },
          replace: true,
          state: { integrationInstalled: result.installationId },
        });
    },
  });
  // A pending install is single-use: a repeated call would report it as expired.
  const started = useRef(false);
  useEffect(() => {
    if (callback.kind !== 'complete' || started.current) return;
    started.current = true;
    complete.mutate({ pendingInstallId: callback.pendingInstallId, code: callback.code });
  }, [callback, complete]);
  if (callback.kind === 'cancelled') return <Outcome message={{ title: 'Cancelled', detail: 'Nothing was added.' }} />;
  if (callback.kind === 'refused') return <Outcome message={installRefusal(callback.code)} />;
  if (callback.kind === 'invalid')
    return (
      <Outcome message={{ title: 'Add to a Slack workspace', detail: 'This address is incomplete. Start again from Integrations.' }} />
    );
  if (complete.error instanceof NetworkError && complete.error.unconfirmed)
    return (
      <Outcome
        unconfirmed
        message={{ title: 'Add to a Slack workspace', detail: 'We could not confirm this change. Check Integrations before trying again.' }}
      />
    );
  if (complete.isError)
    return (
      <CallbackLayout>
        <PageTitle title="Add to a Slack workspace" />
        <Failure className="my-0" error={complete.error} />
      </CallbackLayout>
    );
  if (complete.data && complete.data.outcome !== 'Installed')
    return <Outcome message={installFailure(complete.data.outcome, complete.data.slackErrorCode)} />;
  return (
    <CallbackLayout>
      <PageTitle title="Add to a Slack workspace" />
      <Status>Adding to the Slack workspace…</Status>
    </CallbackLayout>
  );
}
