import { useEffect, useId, useReducer, useState, type FormEvent, type ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { ExternalLinkIcon, Loader2Icon } from 'lucide-react';
import { browserSetSlackAppCredentials, browserSetSlackAppEnabled, type BrowserSlackApp } from '../../api/generated';
import { BrowserError, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { Callout, Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { CodeSnippet, CopyButton } from '../../components/corfedo/CodeSnippet';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { useDialog } from '../../components/corfedo/dialogs';
import {
  SectionChange,
  SettingDialog,
  SettingRow,
  SettingRows,
  useSettingDialog,
  type SettingDialogClose,
} from '../../components/corfedo/SettingRows';
import { DoneSetupStep, SetupPath, SetupStep } from '../../components/corfedo/SetupSteps';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { ago, formatDateTime } from '../../lib/time';
import { Field } from '../connect/ApiKeyForm';
import { appStatusLabels, checkFailure, checkOutcome, readyToAddLabel } from './integrations';
import { AppActions, RemoveAppDialog, UsedIn, useAppUse } from './AppParts';
import { settingUp, setupPageSteps, setupPhases, slackReach } from './appSetup';
import { SlackIcon, StateBadge } from './parts';
import { slack } from './providers/slack';
import { integrationKeys, refreshIntegrations, slackAppQuery } from './queries';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { NotFound } from '../../components/corfedo/NotFound';

const trail = (
  <Link to="/settings/integrations" className="hover:underline">
    Integrations
  </Link>
);
const loading = (
  <>
    <PageTitle title="Slack app" trail={trail} />
    <Loading>Loading Slack app…</Loading>
  </>
);
/** How long the page waits for Corfedo's first connection with a newly saved app-level token before saying it has not connected yet. */
const checkWait = 60_000;

/**
 * `/settings/integrations/slack/apps/:appId`: a Slack app. An own app shows its setup steps as the
 * page until an integration first uses it, unless it is disabled; otherwise the page shows where the app is used, its latest check, the values
 * to enter in Slack and its credentials.
 */
export function SlackAppPage({ appId }: { appId: string }) {
  const scope = useSecurityScope();
  // A Socket Mode token is checked by Corfedo's connection, so the page refreshes until its check arrives or the wait ends.
  const [checking, setChecking] = useState(() => Date.now());
  const query = useQuery({
    ...slackAppQuery(scope, appId),
    refetchInterval: (current) => (awaitingCheck(current.state.data) && Date.now() - checking < checkWait ? 5000 : false),
  });
  // Renders once more when the wait ends, since refreshing stops then.
  const [, rerender] = useReducer((x: number) => x + 1, 0);
  useEffect(() => {
    const timer = setTimeout(rerender, Math.max(0, checkWait - (Date.now() - checking)));
    return () => clearTimeout(timer);
  }, [checking]);
  if (query.isPending) return loading;
  if (query.error instanceof BrowserError && query.error.status === 404)
    return (
      <NotFound title="Slack app not found" action={<Link to="/settings/integrations">All integrations</Link>}>
        It doesn’t exist in this workspace.
      </NotFound>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title="Slack app" trail={trail} />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  return (
    <SlackApp
      app={query.data}
      waited={Date.now() - checking >= checkWait}
      onSaved={() => setChecking(Date.now())}
      recheck={() => {
        setChecking(Date.now());
        void query.refetch();
      }}
    />
  );
}

/** A Socket Mode app whose current token has no check yet. */
function awaitingCheck(app: BrowserSlackApp | undefined) {
  return (
    !!app &&
    app.summary.kind === 'Tenant' &&
    app.summary.ingress === 'Socket' &&
    app.appTokenSet &&
    !app.check &&
    app.summary.status !== 'Disabled'
  );
}

/** Stores the app the server returned and refreshes the reads that follow it. */
function useStore() {
  const scope = useSecurityScope();
  return (saved: BrowserSlackApp) => {
    scope.queries.setQueryData(integrationKeys.app(scope, saved.summary.appId), saved);
    refreshIntegrations(scope);
  };
}

function SlackApp({ app, waited, onSaved, recheck }: { app: BrowserSlackApp; waited: boolean; onSaved: () => void; recheck: () => void }) {
  const write = useWriteAction('IntegrationsWrite');
  const writable = offered(write);
  const scope = useSecurityScope();
  const store = useStore();
  const { summary } = app;
  const dialog = useDialog<'disable' | 'remove'>();
  const navigate = useNavigate();
  const use = useAppUse(summary.appId);
  const credentials = useSettingDialog();
  const tenant = summary.kind === 'Tenant';
  const steps = settingUp(summary, use);
  const outcome = checkOutcome(app.check);
  const enable = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetSlackAppEnabled({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { appId: summary.appId },
            body: { expectedRevision: summary.revision, enabled: true },
          }),
        ),
      ),
    onSuccess: store,
  });
  // Which layout the page has depends on whether an integration ever used the app.
  if (steps === undefined)
    return use.error ? (
      <>
        <PageTitle title="Slack app" trail={trail} />
        <Failure error={use.error} retry={use.retry} />
      </>
    ) : (
      loading
    );
  return (
    <div className="max-w-3xl">
      <PageTitle
        title={summary.name}
        page={`${summary.name} · Integrations`}
        trail={trail}
        icon={<SlackIcon />}
        badges={<StateBadge state={steps && summary.status === 'Ready' ? readyToAddLabel : appStatusLabels[summary.status]} />}
        actions={
          writable && (
            <AppActions app={summary} ui={slack} use={use} write={write} dialog={dialog} onEnable={() => enable.mutate()} steps={steps} />
          )
        }
      >
        Slack app
        {summary.slackAppId && (
          <>
            {' '}
            <span className="font-mono text-code">{summary.slackAppId}</span>
          </>
        )}
        {!tenant && ' · Provided by Corfedo'}
      </PageTitle>
      {steps && <SetupPath phases={setupPhases.Slack} current={0} />}
      {enable.isError && <Failure error={enable.error} title="The app was not enabled" />}

      {steps ? (
        <Steps app={app} writable={writable} waited={waited} onSaved={onSaved} recheck={recheck} />
      ) : (
        <>
          {summary.status === 'Disabled' ? (
            <Callout tone="warning" className="mb-8" title="People get no answers from it until it is enabled." />
          ) : (
            tenant &&
            outcome &&
            !outcome.ok && (
              <Callout
                tone="danger"
                className="mb-8"
                title={checkFailure(outcome.code).text}
                action={
                  writable && (
                    <Button variant="outline" className="border-current bg-transparent" onClick={credentials.show}>
                      Replace credentials
                    </Button>
                  )
                }
              >
                {checkFailure(outcome.code).code && <span className="font-mono text-code">{outcome.code}</span>}
              </Callout>
            )
          )}
          <UsedIn app={summary} ui={slack} use={use} writable={writable} />
          {tenant && (
            <>
              <Section title="Connection">
                <SettingRows>
                  <CheckRow app={app} waited={waited} recheck={recheck} />
                </SettingRows>
              </Section>
              <Section title="Values for Slack">
                <Registration app={app} />
              </Section>
              <Section
                title="Credentials"
                actions={
                  writable &&
                  summary.status !== 'Disabled' && <SectionChange change={credentials} action="Replace" label="Replace credentials" />
                }
              >
                <CredentialRows app={app} />
              </Section>
            </>
          )}
        </>
      )}
      {credentials.open && <CredentialsDialog app={app} onClose={credentials.close} onSaved={onSaved} />}
      {dialog.shown === 'disable' && <Disable app={app} onClose={dialog.close} />}
      {dialog.shown === 'remove' && (
        <RemoveAppDialog
          app={summary}
          ui={slack}
          onClose={dialog.close}
          onRemoved={() => void navigate({ to: '/settings/integrations', replace: true })}
        />
      )}
    </div>
  );
}

/**
 * An own app's setup steps: the setup page's two steps as done lines with what was chosen, then, numbered on from them, create the app in
 * Slack, enter its credentials, verify the request URL and add it. The last step holds the page's primary action once the app is ready.
 */
function Steps({
  app,
  writable,
  waited,
  onSaved,
  recheck,
}: {
  app: BrowserSlackApp;
  writable: boolean;
  waited: boolean;
  onSaved: () => void;
  recheck: () => void;
}) {
  const http = app.summary.ingress === 'Http';
  const ready = app.summary.status === 'Ready';
  return (
    <div className="grid gap-8">
      <div className="grid gap-2">
        <DoneSetupStep number={1} title={setupPageSteps.Slack.reach} value={slackReach[app.summary.ingress]} />
        <DoneSetupStep number={2} title={setupPageSteps.Slack.name} value={app.summary.name} />
      </div>
      <SetupStep
        number={3}
        title="Create the app in Slack"
        description="In Slack, create a new app from a manifest, choose the Slack workspace and paste this manifest."
      >
        <a
          href="https://api.slack.com/apps?new_app=1"
          target="_blank"
          rel="noreferrer"
          className="inline-flex w-fit items-center gap-1.5 font-medium link"
        >
          Open Slack apps
          <ExternalLinkIcon className="size-4" aria-hidden="true" />
          <span className="sr-only">(opens in a new tab)</span>
        </a>
        {app.manifest && <CodeSnippet title="manifest.json" language="json" code={JSON.stringify(JSON.parse(app.manifest), null, 2)} />}
      </SetupStep>
      <SetupStep number={4} title="Enter the app’s credentials" description="From the app’s Basic Information page in Slack.">
        {writable ? (
          <CredentialsForm app={app} onSaved={onSaved} />
        ) : (
          <p className="text-muted-foreground">Only integration administrators can enter credentials.</p>
        )}
        {!http && app.appTokenSet && (
          <SettingRows>
            <CheckRow app={app} waited={waited} recheck={recheck} />
          </SettingRows>
        )}
      </SetupStep>
      {http && app.requestUrl && (
        <SetupStep
          number={5}
          title="Verify the request URL"
          description="In Slack, open the app’s Event Subscriptions page and select Retry next to the request URL. Slack checks that it reaches Corfedo."
        >
          <RequestUrl url={app.requestUrl} />
          {app.signingSecretSet && (
            <SettingRows>
              <CheckRow app={app} waited={waited} recheck={recheck} />
            </SettingRows>
          )}
        </SetupStep>
      )}
      <SetupStep
        number={http ? 6 : 5}
        title={slack.addTo}
        description={
          !ready
            ? http
              ? 'Available once the credentials are saved.'
              : 'Available once Corfedo has connected to Slack with the app-level token.'
            : writable && 'Choose the profile and repositories for answers, then choose the Slack workspace.'
        }
      >
        {ready && writable && (
          <Button asChild className="w-fit">
            <Link to={slack.routes.add} params={{ appId: app.summary.appId }}>
              {slack.addTo}
            </Link>
          </Button>
        )}
      </SetupStep>
    </div>
  );
}

function RequestUrl({ url }: { url: string }) {
  return (
    <div className="flex min-w-0 flex-wrap items-center gap-2 rounded-lg border bg-card px-3 py-2">
      <span className="min-w-0 flex-1 break-all font-mono text-code">{url}</span>
      <CopyButton text={url} label="Copy URL" />
    </div>
  );
}

/** The app's latest check, or that it is awaited; a failure says what to do. */
function CheckRow({ app, waited, recheck }: { app: BrowserSlackApp; waited: boolean; recheck: () => void }) {
  const write = useWriteAction('IntegrationsWrite');
  const http = app.summary.ingress === 'Http';
  const outcome = checkOutcome(app.check);
  const at = (time: string) => (
    <time dateTime={time} title={formatDateTime(time)} className="text-muted-foreground">
      {' '}
      · {ago(time)}
    </time>
  );
  let value: ReactNode;
  let action: ReactNode;
  if (outcome?.ok) value = <span className="text-foreground">Connected{at(outcome.at)}</span>;
  else if (outcome) {
    const failure = checkFailure(outcome.code);
    value = (
      <span className="text-danger">
        {failure.text}
        {failure.code && (
          <>
            {' '}
            <span className="font-mono text-code">{failure.code}</span>
          </>
        )}
        {at(outcome.at)}
      </span>
    );
  } else if (http) value = 'Not verified yet. In Slack, select Retry next to the request URL on the app’s Event Subscriptions page.';
  else if (!waited)
    value = (
      <span role="status" className="inline-flex items-center gap-1.5">
        <Loader2Icon className="size-4 motion-safe:animate-spin" aria-hidden="true" />
        Checking the token with Slack…
      </span>
    );
  else {
    value = 'Slack hasn’t accepted the connection yet. Check the app-level token and its connections:write scope.';
    action = (
      <WriteButton action={write} variant="outline" size="sm" onClick={recheck}>
        Check again
      </WriteButton>
    );
  }
  return <SettingRow name="Slack" value={value} action={action} />;
}

/** A ready app's registration; the manifest, needed again only when Corfedo needs new permissions, is shown on request. */
function Registration({ app }: { app: BrowserSlackApp }) {
  const [shown, setShown] = useState(false);
  const id = useId();
  const manifest = app.manifest && JSON.stringify(JSON.parse(app.manifest), null, 2);
  return (
    <SettingRows>
      {app.requestUrl && (
        <SettingRow
          name="Request URL"
          value={<span className="break-all font-mono text-code">{app.requestUrl}</span>}
          action={<CopyButton text={app.requestUrl} label="Copy" aria-label="Copy the request URL" />}
        />
      )}
      <SettingRow
        name="Redirect URLs"
        value={
          <span className="grid gap-0.5 break-all font-mono text-code">
            <span>{app.installRedirectUrl}</span>
            <span>{app.linkRedirectUrl}</span>
          </span>
        }
      />
      {manifest && (
        <SettingRow
          name="Manifest"
          value="Paste it into the app’s settings in Slack when Corfedo needs new permissions."
          action={
            <span className="flex flex-wrap justify-end gap-2">
              <Button variant="outline" size="sm" aria-expanded={shown} aria-controls={id} onClick={() => setShown((x) => !x)}>
                {shown ? 'Hide' : 'Show'}
              </Button>
              <CopyButton text={manifest} label="Copy" aria-label="Copy the manifest" />
            </span>
          }
        >
          {shown && (
            <div id={id}>
              <CodeSnippet title="manifest.json" language="json" code={manifest} />
            </div>
          )}
        </SettingRow>
      )}
    </SettingRows>
  );
}

function CredentialRows({ app }: { app: BrowserSlackApp }) {
  const http = app.summary.ingress === 'Http';
  const saved = (set: boolean) => (set ? 'Set' : 'Not set');
  return (
    <SettingRows>
      <SettingRow name="App ID" value={<span className="font-mono text-code">{app.summary.slackAppId}</span>} />
      <SettingRow name="Client ID" value={<span className="font-mono text-code">{app.clientId}</span>} />
      <SettingRow name="Client secret" value={saved(app.clientSecretSet)} />
      <SettingRow name={http ? 'Signing secret' : 'App-level token'} value={saved(http ? app.signingSecretSet : app.appTokenSet)} />
    </SettingRows>
  );
}

function CredentialsDialog({ app, onClose, onSaved }: { app: BrowserSlackApp; onClose: SettingDialogClose; onSaved: () => void }) {
  const write = useWriteAction('IntegrationsWrite');
  const credentials = useCredentials(app, () => {
    onSaved();
    onClose('saved');
  });
  return (
    <SettingDialog
      title="Replace credentials"
      description="From the app’s Basic Information page in Slack. A saved secret is kept unless you enter a new one."
      action="Save credentials"
      write={write}
      pending={credentials.save.isPending}
      error={credentials.save.error}
      errorTitle="The credentials were not saved"
      onSubmit={credentials.submit}
      onClose={onClose}
    >
      <CredentialFields {...credentials.fields} />
    </SettingDialog>
  );
}

/** The credentials step's form, saved from the step itself. */
function CredentialsForm({ app, onSaved }: { app: BrowserSlackApp; onSaved: () => void }) {
  const write = useWriteAction('IntegrationsWrite');
  const { save, submit, fields } = useCredentials(app, onSaved);
  return (
    <form
      noValidate
      onSubmit={(event: FormEvent) => {
        event.preventDefault();
        submit();
      }}
      aria-label="Credentials"
      aria-busy={save.isPending}
      className="grid max-w-xl gap-4"
    >
      <CredentialFields {...fields} />
      {save.isError && <Failure className="my-0" error={save.error} title="The credentials were not saved" />}
      <div className="flex flex-wrap items-center gap-2">
        <WriteButton action={write} type="submit" disabled={save.isPending}>
          {save.isPending && <Loader2Icon className="animate-spin" aria-hidden="true" />}
          {save.isPending ? 'Saving…' : 'Save credentials'}
        </WriteButton>
      </div>
    </form>
  );
}

type Credentials = Record<'slackAppId' | 'clientId' | 'clientSecret' | 'secret', string>;

/** The app's Slack identity and write-only secrets as entered, and their save: a saved secret is kept unless a new one is entered. */
function useCredentials(app: BrowserSlackApp, onSaved: () => void) {
  const scope = useSecurityScope();
  const store = useStore();
  const { summary } = app;
  const http = summary.ingress === 'Http';
  const [values, setValues] = useState<Credentials>(() => ({
    slackAppId: summary.slackAppId ?? '',
    clientId: app.clientId ?? '',
    clientSecret: '',
    secret: '',
  }));
  const [attempted, setAttempted] = useState(false);
  const save = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetSlackAppCredentials({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { appId: summary.appId },
            body: {
              expectedRevision: summary.revision,
              slackAppId: values.slackAppId.trim(),
              clientId: values.clientId.trim(),
              clientSecret: values.clientSecret.trim() || null,
              signingSecret: http ? values.secret.trim() || null : null,
              appToken: http ? null : values.secret.trim() || null,
            },
          }),
        ),
      ),
    onSuccess: (result) => {
      store(result);
      setValues((current) => ({ ...current, clientSecret: '', secret: '' }));
      onSaved();
    },
  });
  const secretSet = http ? app.signingSecretSet : app.appTokenSet;
  const missing: keyof Credentials | undefined = !values.slackAppId.trim()
    ? 'slackAppId'
    : !values.clientId.trim()
      ? 'clientId'
      : !app.clientSecretSet && !values.clientSecret.trim()
        ? 'clientSecret'
        : !secretSet && !values.secret.trim()
          ? 'secret'
          : undefined;
  const submit = () => {
    setAttempted(true);
    if (!missing) save.mutate();
  };
  return {
    save,
    submit,
    fields: {
      app,
      values,
      onChange: (next: Partial<Credentials>) => setValues((current) => ({ ...current, ...next })),
      invalid: attempted ? missing : undefined,
    },
  };
}

function CredentialFields({
  app,
  values,
  onChange,
  invalid,
}: {
  app: BrowserSlackApp;
  values: Credentials;
  onChange: (next: Partial<Credentials>) => void;
  /** The first field still needed, once a save was attempted. */
  invalid?: keyof Credentials;
}) {
  const id = useId();
  const http = app.summary.ingress === 'Http';
  const secretSet = http ? app.signingSecretSet : app.appTokenSet;
  const error = (field: keyof Credentials, text: string) => (invalid === field ? text : undefined);
  const kept = (set: boolean) => (set ? 'Saved. Leave empty to keep it.' : undefined);
  return (
    <>
      <Field id={`${id}-app`} label="App ID" error={error('slackAppId', 'Enter the app ID.')}>
        <Input
          id={`${id}-app`}
          value={values.slackAppId}
          onChange={(event) => onChange({ slackAppId: event.target.value })}
          autoComplete="off"
          spellCheck={false}
          aria-invalid={invalid === 'slackAppId'}
          className="max-w-[20rem] font-mono text-code"
        />
      </Field>
      <Field id={`${id}-client`} label="Client ID" error={error('clientId', 'Enter the client ID.')}>
        <Input
          id={`${id}-client`}
          value={values.clientId}
          onChange={(event) => onChange({ clientId: event.target.value })}
          autoComplete="off"
          spellCheck={false}
          aria-invalid={invalid === 'clientId'}
          className="max-w-[20rem] font-mono text-code"
        />
      </Field>
      <Field
        id={`${id}-client-secret`}
        label="Client secret"
        hint={kept(app.clientSecretSet)}
        error={error('clientSecret', 'Enter the client secret.')}
      >
        <Input
          id={`${id}-client-secret`}
          type="password"
          value={values.clientSecret}
          onChange={(event) => onChange({ clientSecret: event.target.value })}
          autoComplete="off"
          aria-invalid={invalid === 'clientSecret'}
          aria-describedby={app.clientSecretSet ? `${id}-client-secret-hint` : undefined}
          className="max-w-[30rem]"
        />
      </Field>
      <Field
        id={`${id}-secret`}
        label={http ? 'Signing secret' : 'App-level token'}
        error={error('secret', http ? 'Enter the signing secret.' : 'Enter the app-level token.')}
        hint={kept(secretSet) ?? (http ? undefined : 'Create one with the connections:write scope under App-Level Tokens.')}
      >
        <Input
          id={`${id}-secret`}
          type="password"
          value={values.secret}
          onChange={(event) => onChange({ secret: event.target.value })}
          autoComplete="off"
          aria-describedby={`${id}-secret-hint`}
          aria-invalid={invalid === 'secret'}
          className="max-w-[30rem]"
        />
      </Field>
    </>
  );
}

function Disable({ app, onClose }: { app: BrowserSlackApp; onClose: () => void }) {
  const write = useWriteAction('IntegrationsWrite');
  const scope = useSecurityScope();
  const store = useStore();
  const disable = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetSlackAppEnabled({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { appId: app.summary.appId },
            body: { expectedRevision: app.summary.revision, enabled: false },
          }),
        ),
      ),
    onSuccess: (saved) => {
      store(saved);
      onClose();
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Disable ${app.summary.name}?`}
      destructive
      action="Disable"
      pendingAction="Disabling…"
      description={<p>People get no answers from it in any Slack workspace, and answers in progress stop. Enable it again to continue.</p>}
      pending={disable.isPending}
      error={disable.error ?? undefined}
      errorTitle="The app was not disabled"
      onConfirm={() => disable.mutate()}
      onClose={onClose}
    />
  );
}
