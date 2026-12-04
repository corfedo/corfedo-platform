import { useEffect, useId, useRef, useState, type FormEvent, type RefObject } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate, useSearch } from '@tanstack/react-router';
import { Loader2Icon } from 'lucide-react';
import {
  browserCompleteTeamsBinding,
  browserConfirmTeamsBinding,
  browserCreateTeamsApp,
  browserEndTeamsBinding,
  browserStartTeamsBinding,
  type BrowserIntegrationSelectionMode,
  type BrowserTeamsAppSummary,
  type BrowserTeamsBinding,
  type BrowserTeamsBindingResult,
} from '../../api/generated';
import { BrowserError, NetworkError, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useHandoff } from '../../app/handoff';
import { offered, useWriteAction } from '../../app/writeAction';
import { Callout, Failure, Loading, PageTitle, Status } from '../../components/Primitives';
import { CopyButton } from '../../components/corfedo/CodeSnippet';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { useDialog } from '../../components/corfedo/dialogs';
import { RadioOptions, type RadioOption } from '../../components/corfedo/RadioOptions';
import { BeforeYouStart, SetupPath, SetupStep } from '../../components/corfedo/SetupSteps';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { formatDate } from '../../lib/time';
import { Field } from '../connect/ApiKeyForm';
import { profilesQuery } from '../conversations/data/queries';
import type { Choice } from '../access/Selection';
import { useAppUse } from './AppParts';
import { settingUp, setupPageSteps, setupPhases } from './appSetup';
import { addableApps, bindingFailure, bindingStatusLabels, consentCallback } from './integrations';
import { AppChoice, CallbackLayout, RepositoryChoice, StateBadge, TeamsIcon } from './parts';
import { teams } from './providers/teams';
import { integrationKeys, integrationsQuery, refreshIntegrations, teamsAppQuery, teamsAppsQuery, teamsBindingQuery } from './queries';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';
import { NotFound } from '../../components/corfedo/NotFound';

const teamsTrail = (
  <Link to="/settings/integrations" className="hover:underline">
    Integrations
  </Link>
);
const readOnly = <p className="text-muted-foreground">Only integration administrators can set up Microsoft Teams.</p>;

/** What setting up a Teams app and adding it needs, on the setup page. The administrator who sets it up may not have the Microsoft access themselves. */
const teamsNeeds = [
  'An Azure subscription in your Microsoft organization’s directory to create the bot, or the Teams Developer Portal without one.',
  'Access to the Microsoft Entra admin center, to set up the bot’s app.',
  'Permission to upload apps to your organization’s app catalog in Teams.',
  'The Cloud Application Administrator role or higher, to approve Corfedo for the organization at the end.',
  'This workspace’s address reachable from the internet. Teams sends requests to it.',
];

/**
 * `/settings/integrations/teams/apps/new`: what the setup needs and the app's name; Continue creates the app and opens its remaining steps. A
 * workspace that has a Teams app of its own reads when another is needed.
 */
export function NewTeamsAppPage() {
  const write = useWriteAction('IntegrationsWrite');
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const writable = offered(write);
  const another = useQuery(teamsAppsQuery(scope)).data?.apps.some((x) => x.kind === 'Tenant');
  const id = useId();
  const [name, setName] = useState('Corfedo');
  const [attempted, setAttempted] = useState(false);
  const create = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(browserCreateTeamsApp({ client: scope.client, signal, headers: scope.headers, body: { name: name.trim() } })),
      ),
    onSuccess: (app) => {
      refreshIntegrations(scope);
      void navigate({ to: '/settings/integrations/teams/apps/$appId', params: { appId: app.summary.appId }, replace: true });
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
      <PageTitle title="Set up Microsoft Teams" trail={teamsTrail} icon={<TeamsIcon />}>
        People talk to Corfedo in Teams through an app you register with Microsoft.
        {writable && another && (
          <span className="mt-1 block">
            Each app you register connects one Microsoft organization. Set up another to connect a second organization or to add a second
            assistant with its own name.
          </span>
        )}
      </PageTitle>
      {writable && <SetupPath phases={setupPhases.Teams} current={0} />}
      {!writable ? (
        readOnly
      ) : (
        <form noValidate onSubmit={submit} aria-label="Set up Microsoft Teams" aria-busy={create.isPending} className="grid gap-8">
          <BeforeYouStart
            intro="You or a Microsoft administrator of the organization you connect need the following. The next page has the steps to send them."
            items={teamsNeeds}
          />
          <SetupStep number={1} title={setupPageSteps.Teams.name}>
            <Field
              id={`${id}-name`}
              label="Name"
              hint="Shown in Teams as the app people talk to."
              error={attempted && missing ? 'Enter a name.' : undefined}
            >
              <Input
                id={`${id}-name`}
                value={name}
                onChange={(event) => setName(event.target.value)}
                maxLength={30}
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
 * `/settings/integrations/teams/apps/:appId/install`: the Microsoft organization's name, the profile and repositories a new integration starts
 * with, then who approves Corfedo in Microsoft: the administrator, who continues at Microsoft, or someone else, who gets the link of an approval
 * request. An organization that already has the app keeps its own settings. With several apps that can be added, the App field opens another
 * app's page. The line under the app says when another app is needed and links to setting one up. An app that cannot be added again
 * (`canAdd` of the provider) shows the integration that uses it instead of the form.
 */
export function AddToTeamsPage({ appId }: { appId: string }) {
  const scope = useSecurityScope();
  const writable = offered(useWriteAction('IntegrationsWrite'));
  const app = useQuery(teamsAppQuery(scope, appId));
  const apps = useQuery(teamsAppsQuery(scope));
  const use = useAppUse(appId);
  const integrations = useQuery(integrationsQuery(scope));
  const usedIn = integrations.data?.installations.find((x) => x.app.appId === appId);
  return (
    <div className="max-w-3xl">
      <PageTitle
        title="Add to Microsoft Teams"
        page={app.data ? `Add ${app.data.summary.name} to Microsoft Teams` : 'Add to Microsoft Teams'}
        trail={teamsTrail}
        icon={<TeamsIcon />}
      />
      {/* Adding an own app for the first time is the second phase of its setup. */}
      {writable && app.data?.summary.status === 'Ready' && settingUp(app.data.summary, use) && (
        <SetupPath phases={setupPhases.Teams} current={1} />
      )}
      {!writable ? (
        readOnly
      ) : app.isPending || integrations.isPending ? (
        <Loading>Loading Teams app…</Loading>
      ) : app.isError ? (
        <Failure error={app.error} retry={() => void app.refetch()} />
      ) : integrations.isError ? (
        <Failure error={integrations.error} retry={() => void integrations.refetch()} />
      ) : app.data.summary.status !== 'Ready' ? (
        <p className="text-muted-foreground">
          {app.data.summary.status === 'Disabled' ? 'This app is disabled. Enable it to add it.' : 'Finish this app’s setup to add it.'}{' '}
          <Link to="/settings/integrations/teams/apps/$appId" params={{ appId }} className="link">
            Open the app
          </Link>
        </p>
      ) : usedIn && !teams.canAdd(app.data.summary, true) ? (
        <p className="text-muted-foreground">
          {app.data.summary.name} is connected to{' '}
          <Link to="/settings/integrations/$integrationId" params={{ integrationId: usedIn.installationId }} className="link">
            {usedIn.externalWorkspaceName}
          </Link>
          . {teams.addedOnce} To connect another,{' '}
          <Link to="/settings/integrations/teams/apps/new" className="link">
            set up another app
          </Link>
          .
        </p>
      ) : (
        <AddForm
          appId={appId}
          apps={addableApps(apps.data?.apps ?? [], teams, integrations.data.installations)}
          provided={app.data.summary.kind === 'Deployment'}
        />
      )}
    </div>
  );
}

/** Who approves Corfedo in Microsoft: the administrator who adds it, or a Microsoft administrator who gets a link. */
type Approver = 'self' | 'other';

const approvers: RadioOption<Approver>[] = [
  { value: 'self', title: 'I am a Microsoft administrator', line: 'You sign in to Microsoft and approve Corfedo now.' },
  { value: 'other', title: 'Someone else is', line: 'You get a link to send them. They need no Corfedo account.' },
];

/** `apps` are the apps that can be added now; `provided` says the app is provided by Corfedo, not the workspace's own. */
function AddForm({ appId, apps, provided }: { appId: string; apps: readonly BrowserTeamsAppSummary[]; provided: boolean }) {
  const write = useWriteAction('IntegrationsWrite');
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const id = useId();
  const profiles = useQuery(profilesQuery(scope));
  const [tenantName, setTenantName] = useState('');
  const [profileId, setProfileId] = useState<string>();
  const [mode, setMode] = useState<BrowserIntegrationSelectionMode>('All');
  const [chosen, setChosen] = useState<Choice[]>([]);
  const [approver, setApprover] = useState<Approver>();
  const [attempted, setAttempted] = useState(false);
  const start = useMutation({
    mutationFn: (forwarded: boolean) =>
      scope.run((signal) =>
        responseData(
          browserStartTeamsBinding({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { appId },
            body: {
              tenantName: tenantName.trim(),
              profileId: chosenProfile,
              selectionMode: mode,
              repositoryIds: mode === 'Only' ? chosen.map((x) => x.id) : [],
              forwarded,
            },
          }),
        ),
      ),
    onSuccess: (result, forwarded) => {
      refreshIntegrations(scope);
      if (forwarded)
        void navigate({ to: '/settings/integrations/teams/requests/$requestId', params: { requestId: result.pendingBindingId } });
      else window.location.assign(result.url);
    },
  });
  const busy = start.isPending || start.isSuccess;
  // Without a profile nothing can be added; the profile step links to creating one.
  const noProfile = profiles.data?.profiles.length === 0;
  // The default profile is preselected; the administrator may choose another.
  const chosenProfile = profileId ?? profiles.data?.profiles.find((profile) => profile.isDefault)?.profileId ?? '';
  const missing = !tenantName.trim()
    ? 'name'
    : !chosenProfile
      ? 'profile'
      : mode === 'Only' && chosen.length === 0
        ? 'repositories'
        : !approver
          ? 'approver'
          : undefined;
  const submit = (event: FormEvent) => {
    event.preventDefault();
    setAttempted(true);
    if (!missing) start.mutate(approver === 'other');
  };
  // The button names what the chosen option starts, and only continues before a choice; while a request runs, what that request started.
  const forwarded = busy ? start.variables === true : approver === 'other';
  return (
    <form noValidate onSubmit={submit} aria-label="Add to Microsoft Teams" aria-busy={busy} className="grid gap-8">
      <AppChoice
        id={`${id}-app`}
        appId={appId}
        apps={apps}
        onChoose={(chosen) =>
          void navigate({ to: '/settings/integrations/teams/apps/$appId/install', params: { appId: chosen }, replace: true })
        }
      >
        {provided ? (
          <>
            This app is provided by Corfedo. To use your own name and credentials,{' '}
            <Link to="/settings/integrations/teams/apps/new" className="link">
              set up your own app
            </Link>
            .
          </>
        ) : (
          <>
            People talk to this app in Teams. Most workspaces need one. To connect a second Microsoft organization or add a second assistant
            with its own name,{' '}
            <Link to="/settings/integrations/teams/apps/new" className="link">
              set up another app
            </Link>
            .
          </>
        )}
      </AppChoice>
      <SetupStep number={1} title="Name the Microsoft organization">
        <Field
          id={`${id}-name`}
          label="Name"
          hint="Usually your company’s name. Shown in Corfedo only."
          error={attempted && missing === 'name' ? 'Enter a name.' : undefined}
        >
          <Input
            id={`${id}-name`}
            value={tenantName}
            onChange={(event) => setTenantName(event.target.value)}
            maxLength={64}
            autoComplete="off"
            className="max-w-[20rem]"
            aria-describedby={`${id}-name-hint`}
            aria-invalid={attempted && missing === 'name'}
          />
        </Field>
      </SetupStep>
      <SetupStep
        number={2}
        title="Choose the profile"
        description="Answers in Teams use its model, tools and instructions. Only people who may use it get answers."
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
        number={3}
        title="Choose the repositories"
        description="Answers in Teams read only these repositories, and only what the person who asks may read."
      >
        <RepositoryChoice mode={mode} onMode={setMode} chosen={chosen} onChosen={setChosen} />
        {attempted && missing === 'repositories' && <p className="text-danger">Choose at least one repository.</p>}
      </SetupStep>
      <SetupStep
        number={4}
        title="Approve Corfedo in Microsoft"
        description="A Microsoft administrator approves Corfedo for the whole organization, which Microsoft
      calls admin consent. It needs at least the Cloud Application Administrator role."
      >
        <RadioOptions label="Who approves" options={approvers} value={approver} onValueChange={setApprover} />
        {attempted && missing === 'approver' && <p className="text-danger">Choose who approves.</p>}
        {start.isError && <Failure className="my-0" error={start.error} title="Adding did not start" />}
        <div className="flex flex-wrap gap-2">
          <WriteButton action={write} type="submit" disabled={busy || noProfile}>
            {busy && <Loader2Icon className="animate-spin" aria-hidden="true" />}
            {forwarded ? 'Create link' : busy ? 'Opening Microsoft…' : approver ? 'Continue in Microsoft' : 'Continue'}
          </WriteButton>
          <Button asChild variant="outline">
            <Link to="/settings/integrations">Cancel</Link>
          </Button>
        </div>
      </SetupStep>
    </form>
  );
}

function Outcome({ title, detail, unconfirmed, retry }: { title: string; detail: string; unconfirmed?: boolean; retry?: () => void }) {
  return (
    <CallbackLayout>
      <PageTitle title={title}>{unconfirmed ? <span className="text-warning">{detail}</span> : detail}</PageTitle>
      <div className="flex flex-wrap gap-2">
        {retry && <Button onClick={retry}>Try again</Button>}
        <Button asChild variant="outline" className="w-fit">
          <Link to="/settings/integrations">Open Integrations</Link>
        </Button>
      </div>
    </CallbackLayout>
  );
}

/** Opens the installation a binding created or kept, which says where it was added. */
function useBound() {
  const navigate = useNavigate();
  return (result: BrowserTeamsBindingResult) => {
    if (result.outcome === 'Bound' && result.installationId)
      void navigate({
        to: '/settings/integrations/$integrationId',
        params: { integrationId: result.installationId },
        replace: true,
        state: { integrationInstalled: result.installationId },
      });
  };
}

/** `/integrations/teams/consent/callback`: completes the binding; success opens the installation, a refused token request may be tried again. */
export function ConsentCallbackPage() {
  const callback = consentCallback(useSearch({ strict: false }));
  const scope = useSecurityScope();
  const bound = useBound();
  const complete = useMutation({
    mutationFn: () =>
      callback.kind !== 'complete'
        ? Promise.reject(new Error('invalid'))
        : scope.run((signal) =>
            responseData(
              browserCompleteTeamsBinding({
                client: scope.client,
                signal,
                headers: scope.headers,
                path: { pendingBindingId: callback.pendingBindingId },
                body: { adminConsent: callback.adminConsent, tenant: callback.tenant ?? null, error: callback.error ?? null },
              }),
            ),
          ),
    onSuccess: (result) => {
      refreshIntegrations(scope);
      bound(result);
    },
  });
  const started = useRef(false);
  useEffect(() => {
    if (callback.kind !== 'complete' || started.current) return;
    started.current = true;
    complete.mutate();
  }, [callback, complete]);
  if (callback.kind === 'invalid')
    return <Outcome title="Add to Microsoft Teams" detail="This address is incomplete. Start again from Integrations." />;
  if (complete.error instanceof NetworkError && complete.error.unconfirmed)
    return (
      <Outcome
        unconfirmed
        title="Add to Microsoft Teams"
        detail="We could not confirm this change. Check Integrations before trying again."
      />
    );
  if (complete.isError)
    return (
      <CallbackLayout>
        <PageTitle title="Add to Microsoft Teams" />
        <Failure className="my-0" error={complete.error} />
      </CallbackLayout>
    );
  if (complete.data && complete.data.outcome !== 'Bound') {
    const failure = bindingFailure(complete.data.outcome, complete.data.entraErrorCode);
    return <Outcome title={failure.title} detail={failure.detail} retry={failure.retry ? () => complete.mutate() : undefined} />;
  }
  return (
    <CallbackLayout>
      <PageTitle title="Add to Microsoft Teams" />
      <Status>Adding to the Microsoft organization…</Status>
    </CallbackLayout>
  );
}

/**
 * `/settings/integrations/teams/requests/:requestId`: an approval request for a Microsoft administrator; the line under its name links to the
 * app's page, which Integrations does not list while it lists the request. While it waits, the link to send. Once approved, a request for the
 * workspace's own app has Finish adding, and a request for an app provided by Corfedo shows the approving organization's tenant ID to confirm;
 * either can be rejected. Opening the page adds nothing: only Finish adding on the Integrations list, which opens it with the `finishAdding`
 * handoff, completes an approved request for an own app on arrival.
 */
export function TeamsBindingPage({ requestId }: { requestId: string }) {
  const scope = useSecurityScope();
  const query = useQuery(teamsBindingQuery(scope, requestId));
  // Whether the page was opened to finish this request, until the request is completed for it. The handoff leaves the history entry when
  // the page opens, so going back to the entry or reloading it only shows the request.
  const intent = useHandoff('finishAdding');
  const finishing = useRef(intent === requestId);
  if (query.isPending)
    return (
      <>
        <PageTitle title="Approval request" trail={teamsTrail} />
        <Loading>Loading approval request…</Loading>
      </>
    );
  if (query.error instanceof BrowserError && query.error.status === 404)
    return (
      <NotFound title="Approval request not found" action={<Link to="/settings/integrations">All integrations</Link>}>
        It doesn’t exist in this workspace.
      </NotFound>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title="Approval request" trail={teamsTrail} />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  return <BindingRequest binding={query.data} finishing={finishing} />;
}

/** `finishing` holds whether the page was opened to finish the request; completing the request clears it. */
function BindingRequest({ binding, finishing }: { binding: BrowserTeamsBinding; finishing: RefObject<boolean> }) {
  const write = useWriteAction('IntegrationsWrite');
  const scope = useSecurityScope();
  const bound = useBound();
  const dialog = useDialog<'reject' | 'cancel'>();
  const store = (saved: BrowserTeamsBinding) => {
    scope.queries.setQueryData(integrationKeys.teamsBinding(scope, saved.pendingBindingId), saved);
    refreshIntegrations(scope);
  };
  const granted = binding.status === 'Granted';
  const app = useQuery({ ...teamsAppQuery(scope, binding.appId), enabled: granted });
  const confirm = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserConfirmTeamsBinding({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { pendingBindingId: binding.pendingBindingId },
          }),
        ),
      ),
    onSuccess: (result) => {
      refreshIntegrations(scope);
      bound(result);
    },
  });
  // Only the organization that registered the workspace's own app can approve it, and no other organization is added for it, so there is
  // no tenant ID to check: Finish adding confirms the approved request, here or once on arrival from the Integrations list.
  const own = granted && app.data?.summary.kind === 'Tenant';
  useEffect(() => {
    if (!own || !finishing.current) return;
    finishing.current = false;
    confirm.mutate();
  }, [own, finishing, confirm]);
  // Stays busy after success until the integration's page replaces this one.
  const adding = confirm.isPending || confirm.data?.outcome === 'Bound';
  const failure =
    confirm.data && confirm.data.outcome !== 'Bound' ? bindingFailure(confirm.data.outcome, confirm.data.entraErrorCode) : undefined;
  const unconfirmed = confirm.error instanceof NetworkError && confirm.error.unconfirmed;
  const addAgain = (
    <Link to="/settings/integrations/teams/apps/$appId/install" params={{ appId: binding.appId }}>
      Add to Microsoft Teams
    </Link>
  );
  // Why an approved request for the workspace's own app did not complete.
  const notAdded = failure ? (
    <Callout tone="danger" title={failure.title}>
      {failure.detail}
    </Callout>
  ) : unconfirmed ? (
    <Callout tone="warning" alert title="We could not confirm this change.">
      Check{' '}
      <Link to="/settings/integrations" className="link">
        Integrations
      </Link>{' '}
      before trying again.
    </Callout>
  ) : (
    confirm.isError && <Failure className="my-0" error={confirm.error} retry={() => confirm.mutate()} />
  );
  return (
    <div className="max-w-3xl">
      <PageTitle
        title={binding.tenantName}
        page={`${binding.tenantName} · Microsoft Teams`}
        trail={teamsTrail}
        icon={<TeamsIcon />}
        badges={<StateBadge state={bindingStatusLabels[binding.status]} />}
      >
        Approval request for{' '}
        <Link to="/settings/integrations/teams/apps/$appId" params={{ appId: binding.appId }} className="link">
          {binding.appName}
        </Link>
      </PageTitle>
      {/* A failure that trying again cannot change ends the request, whatever status it then has. */}
      {failure && !failure.retry ? (
        <Callout
          tone="danger"
          title={failure.title}
          action={
            <Button asChild variant="outline" className="border-current bg-transparent">
              {addAgain}
            </Button>
          }
        >
          {failure.detail}
        </Callout>
      ) : binding.status === 'Waiting' ? (
        <div className="grid gap-4">
          <p>
            Send this link to a Microsoft administrator of {binding.tenantName}. They need no Corfedo account. The link works until{' '}
            {formatDate(binding.expiresAt)}. After they approve, come back and select Finish adding.
          </p>
          <div className="flex min-w-0 flex-wrap items-center gap-2 rounded-lg border bg-card px-3 py-2">
            <span className="min-w-0 flex-1 break-all font-mono text-code">{binding.consentLink}</span>
            <CopyButton text={binding.consentLink} label="Copy link" />
          </div>
          <WriteButton action={write} variant="outline" className="w-fit" onClick={() => dialog.open('cancel')}>
            Cancel request
          </WriteButton>
        </div>
      ) : binding.status === 'Granted' ? (
        app.isError ? (
          <Failure className="my-0" error={app.error} retry={() => void app.refetch()} />
        ) : !app.data ? (
          <Loading>Loading approval request…</Loading>
        ) : own ? (
          <div className="grid gap-4">
            <p>A Microsoft administrator approved Corfedo for {binding.tenantName}.</p>
            {notAdded}
            <div className="flex flex-wrap gap-2">
              <WriteButton action={write} disabled={adding} onClick={() => confirm.mutate()}>
                {adding && <Loader2Icon className="animate-spin" aria-hidden="true" />}
                {adding ? 'Adding…' : 'Finish adding'}
              </WriteButton>
              <WriteButton action={write} variant="outline" disabled={adding} onClick={() => dialog.open('reject')}>
                Reject
              </WriteButton>
            </div>
          </div>
        ) : (
          <div className="grid gap-4">
            <p>
              A Microsoft administrator approved Corfedo in the organization with this tenant ID. Check that it is yours before you add it.
            </p>
            <p className="font-mono text-code">{binding.consentTenantId}</p>
            <p className="text-muted-foreground">Microsoft Entra admin center shows your tenant ID on the Overview page.</p>
            {failure && (
              <Callout tone="danger" title={failure.title}>
                {failure.detail}
              </Callout>
            )}
            {confirm.isError && <Failure className="my-0" error={confirm.error} title="The integration was not added" />}
            <div className="flex flex-wrap gap-2">
              <WriteButton action={write} disabled={confirm.isPending} onClick={() => confirm.mutate()}>
                {confirm.isPending && <Loader2Icon className="animate-spin" aria-hidden="true" />}
                {confirm.isPending ? 'Adding…' : 'Confirm'}
              </WriteButton>
              <WriteButton action={write} variant="outline" disabled={confirm.isPending} onClick={() => dialog.open('reject')}>
                Reject
              </WriteButton>
            </div>
          </div>
        )
      ) : binding.status === 'Confirmed' ? (
        <p>
          Added to {binding.tenantName}.
          {binding.installationId && (
            <>
              {' '}
              <Link to="/settings/integrations/$integrationId" params={{ integrationId: binding.installationId }} className="link">
                Open the integration
              </Link>
            </>
          )}
        </p>
      ) : (
        <div className="grid gap-4">
          <p>
            {
              {
                Declined: 'The Microsoft administrator declined.',
                Rejected: 'You rejected this approval.',
                Cancelled: 'You cancelled this request.',
                Expired: 'This request expired.',
              }[binding.status]
            }
          </p>
          <Button asChild variant="outline" className="w-fit">
            {addAgain}
          </Button>
        </div>
      )}
      {dialog.shown && (
        <EndDialog binding={binding} ending={dialog.shown === 'reject' ? 'Rejected' : 'Cancelled'} onClose={dialog.close} onSaved={store} />
      )}
    </div>
  );
}

function EndDialog({
  binding,
  ending,
  onClose,
  onSaved,
}: {
  binding: BrowserTeamsBinding;
  ending: 'Rejected' | 'Cancelled';
  onClose: () => void;
  onSaved: (saved: BrowserTeamsBinding) => void;
}) {
  const write = useWriteAction('IntegrationsWrite');
  const scope = useSecurityScope();
  const end = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserEndTeamsBinding({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { pendingBindingId: binding.pendingBindingId },
            body: { ending },
          }),
        ),
      ),
    onSuccess: (saved) => {
      onSaved(saved);
      onClose();
    },
  });
  const reject = ending === 'Rejected';
  return (
    <ConfirmDialog
      write={write}
      title={reject ? 'Reject this approval?' : 'Cancel this request?'}
      destructive
      action={reject ? 'Reject' : 'Cancel request'}
      pendingAction={reject ? 'Rejecting…' : 'Cancelling…'}
      description={
        <p>{reject ? 'Nothing is added. Start again to add Corfedo to this organization.' : 'The link stops working. Nothing is added.'}</p>
      }
      pending={end.isPending}
      error={end.error ?? undefined}
      errorTitle="The request was not changed"
      onConfirm={() => end.mutate()}
      onClose={onClose}
    />
  );
}
