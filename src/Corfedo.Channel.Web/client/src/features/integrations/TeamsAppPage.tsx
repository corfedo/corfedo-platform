import { useId, useRef, useState, type FormEvent, type ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { DownloadIcon, ExternalLinkIcon, FileKeyIcon, Loader2Icon } from 'lucide-react';
import {
  browserSetTeamsAppCredentials,
  browserSetTeamsAppEnabled,
  browserTeamsAppPackage,
  type BrowserTeamsApp,
  type BrowserTeamsCredential,
} from '../../api/generated';
import { BrowserError, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { Callout, Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { CopyButton } from '../../components/corfedo/CodeSnippet';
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
import { attachmentName, saveFile } from '../../lib/download';
import { ago, formatDateTime } from '../../lib/time';
import { Field } from '../connect/ApiKeyForm';
import { AppActions, RemoveAppDialog, UsedIn, useAppUse } from './AppParts';
import { settingUp, setupPageSteps, setupPhases } from './appSetup';
import { appStatusLabels, checkOutcome, readyToAddLabel, tokenFailure } from './integrations';
import { StateBadge, TeamsIcon } from './parts';
import { teams, teamsSetupText } from './providers/teams';
import { integrationKeys, refreshIntegrations, teamsAppQuery } from './queries';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { NotFound } from '../../components/corfedo/NotFound';

const trail = (
  <Link to="/settings/integrations" className="hover:underline">
    Integrations
  </Link>
);

/** The address that downloads an app's package. */
const loading = (
  <>
    <PageTitle title="Teams app" trail={trail} />
    <Loading>Loading Teams app…</Loading>
  </>
);

/**
 * `/settings/integrations/teams/apps/:appId`: a Teams app. An own app shows its setup steps as the
 * page until an integration first uses it, unless it is disabled; otherwise the page shows where the app is used, its latest token request, its
 * package, the values to enter at Microsoft and its credentials.
 */
export function TeamsAppPage({ appId }: { appId: string }) {
  const scope = useSecurityScope();
  const query = useQuery(teamsAppQuery(scope, appId));
  if (query.isPending) return loading;
  if (query.error instanceof BrowserError && query.error.status === 404)
    return (
      <NotFound title="Teams app not found" action={<Link to="/settings/integrations">All integrations</Link>}>
        It doesn’t exist in this workspace.
      </NotFound>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title="Teams app" trail={trail} />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  return <TeamsApp app={query.data} />;
}

/** Stores the app the server returned and refreshes the reads that follow it. */
function useStore() {
  const scope = useSecurityScope();
  return (saved: BrowserTeamsApp) => {
    scope.queries.setQueryData(integrationKeys.teamsApp(scope, saved.summary.appId), saved);
    refreshIntegrations(scope);
  };
}

function TeamsApp({ app }: { app: BrowserTeamsApp }) {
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
          browserSetTeamsAppEnabled({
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
  const failure = outcome && !outcome.ok ? tokenFailure(outcome.code) : undefined;
  // Which layout the page has depends on whether an integration ever used the app.
  if (steps === undefined)
    return use.error ? (
      <>
        <PageTitle title="Teams app" trail={trail} />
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
        icon={<TeamsIcon />}
        badges={<StateBadge state={steps && summary.status === 'Ready' ? readyToAddLabel : appStatusLabels[summary.status]} />}
        actions={
          writable && (
            <AppActions app={summary} ui={teams} use={use} write={write} dialog={dialog} onEnable={() => enable.mutate()} steps={steps} />
          )
        }
      >
        Teams app
        {summary.applicationId && (
          <>
            {' '}
            <span className="font-mono text-code">{summary.applicationId}</span>
          </>
        )}
        {!tenant && ' · Provided by Corfedo'}
      </PageTitle>
      {steps && <SetupPath phases={setupPhases.Teams} current={0} />}
      {enable.isError && <Failure error={enable.error} title="The app was not enabled" />}

      {steps ? (
        <Steps app={app} writable={writable} />
      ) : (
        <>
          {summary.status === 'Disabled' ? (
            <Callout tone="warning" className="mb-8" title="People get no answers from it until it is enabled." />
          ) : (
            tenant &&
            failure && (
              <Callout
                tone="danger"
                className="mb-8"
                title={failure.text}
                action={
                  writable && (
                    <Button variant="outline" className="border-current bg-transparent" onClick={credentials.show}>
                      Replace credentials
                    </Button>
                  )
                }
              >
                {failure.code && <span className="font-mono text-code">{failure.code}</span>}
              </Callout>
            )
          )}
          <UsedIn app={summary} ui={teams} use={use} writable={writable} />
          <Section title="App package" description="Upload it in the Teams admin center to make the app available in your organization.">
            <PackageDownload app={app} />
          </Section>
          {tenant && (
            <>
              <Section title="Connection">
                <SettingRows>
                  <CheckRow app={app} />
                </SettingRows>
              </Section>
              <Section title="Values for Microsoft">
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
      {credentials.open && <CredentialsDialog app={app} onClose={credentials.close} />}
      {dialog.shown === 'disable' && <Disable app={app} onClose={dialog.close} />}
      {dialog.shown === 'remove' && (
        <RemoveAppDialog
          app={summary}
          ui={teams}
          onClose={dialog.close}
          onRemoved={() => void navigate({ to: '/settings/integrations', replace: true })}
        />
      )}
    </div>
  );
}

/**
 * An own app's setup steps: the setup page's one step as a done line with the app's name, then, numbered on from it, create the bot, which
 * registers its app in Entra (an Azure Bot, or a Developer Portal bot without an Azure subscription), give that app the redirect URLs and a
 * credential, enter the credentials, upload the package and add it. The last step holds the page's primary action once the app is ready. Above the steps, for someone who cannot open Microsoft's admin pages, Copy steps copies them as text for a Microsoft administrator
 * (`teamsSetupText`) and Show steps shows that text.
 */
function Steps({ app, writable }: { app: BrowserTeamsApp; writable: boolean }) {
  const ready = app.summary.status === 'Ready';
  const redirectUrls = [app.consentRedirectUrl, app.forwardedConsentRedirectUrl, app.linkRedirectUrl];
  const [shown, setShown] = useState(false);
  const id = useId();
  const text = teamsSetupText({ name: app.summary.name, redirectUrls, messagingEndpoint: app.messagingEndpoint });
  return (
    <div className="grid gap-8">
      <div className="grid gap-3">
        <p className="max-w-[75ch] text-muted-foreground">
          Creating the bot, setting up its app and uploading the app happen in Microsoft’s admin pages. If you cannot open them, send these
          steps to your Microsoft administrator.
        </p>
        <div className="flex flex-wrap gap-2">
          <CopyButton text={text} label="Copy steps" variant="outline" className="text-foreground" />
          <Button variant="outline" size="sm" aria-expanded={shown} aria-controls={id} onClick={() => setShown((x) => !x)}>
            {shown ? 'Hide steps' : 'Show steps'}
          </Button>
        </div>
        {shown && (
          <p id={id} className="max-w-[75ch] rounded-lg border bg-card px-3 py-2.5 break-words whitespace-pre-wrap">
            {text}
          </p>
        )}
      </div>
      <DoneSetupStep number={1} title={setupPageSteps.Teams.name} value={app.summary.name} />
      <SetupStep
        number={2}
        title="Create the bot"
        description="In Azure, in your Microsoft organization’s directory, create an Azure Bot of type Single
      Tenant with a new app ID. Set this messaging endpoint and add the Microsoft Teams channel. Without an Azure subscription, create the bot in the Teams
      Developer Portal instead and choose HTTPS endpoint for this messaging endpoint."
      >
        <span className="flex flex-wrap gap-x-6 gap-y-2">
          <External href="https://portal.azure.com/#create/Microsoft.AzureBot">Open Azure</External>
          <External href="https://dev.teams.microsoft.com/bots">Open Teams Developer Portal</External>
        </span>
        <Urls urls={[app.messagingEndpoint]} />
        <p className="text-muted-foreground">
          Only the Microsoft account that creates the bot in the Developer Portal can change it later.
        </p>
      </SetupStep>
      <SetupStep
        number={3}
        title="Set up the bot’s app in Microsoft Entra"
        description="The bot registered an app in Microsoft Entra. Open it in the Microsoft
      Entra admin center and add these redirect URLs as Web redirect URLs. Then upload a certificate, or add a client secret."
      >
        <External href="https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade">
          Open Microsoft Entra
        </External>
        <Urls urls={redirectUrls} />
      </SetupStep>
      <SetupStep
        number={4}
        title="Enter the app’s credentials"
        description="From the app’s Overview page in Microsoft Entra. Microsoft recommends a certificate. A saved certificate or secret is kept unless you enter a new one."
      >
        {writable ? (
          <CredentialsForm app={app} />
        ) : (
          <p className="text-muted-foreground">Only integration administrators can enter credentials.</p>
        )}
        {app.credential && (
          <SettingRows>
            <CheckRow app={app} />
          </SettingRows>
        )}
      </SetupStep>
      <SetupStep
        number={5}
        title="Upload the app to Teams"
        description="Download the app package. In Teams, open the app store, select Manage your apps and
      upload it to your organization’s app catalog. Or upload it in the Teams admin center under Manage apps, or send it to your Microsoft administrator. People
      find the app in Teams only after this."
      >
        <External href="https://admin.teams.microsoft.com/policies/manage-apps">Open Teams admin center</External>
        <PackageDownload app={app} />
      </SetupStep>
      <SetupStep
        number={6}
        title={teams.addTo}
        description={
          !ready
            ? 'Available once Microsoft accepts the credentials.'
            : writable && 'Choose the profile and repositories for answers, then get a Microsoft administrator’s approval.'
        }
      >
        {ready && writable && (
          <Button asChild className="w-fit">
            <Link to={teams.routes.add} params={{ appId: app.summary.appId }}>
              {teams.addTo}
            </Link>
          </Button>
        )}
      </SetupStep>
    </div>
  );
}

function External({ href, children }: { href: string; children: ReactNode }) {
  return (
    <a href={href} target="_blank" rel="noreferrer" className="inline-flex w-fit items-center gap-1.5 font-medium link">
      {children}
      <ExternalLinkIcon className="size-4" aria-hidden="true" />
      <span className="sr-only">(opens in a new tab)</span>
    </a>
  );
}

function Urls({ urls }: { urls: string[] }) {
  return (
    <div className="grid gap-2">
      {urls.map((url) => (
        <div key={url} className="flex min-w-0 flex-wrap items-center gap-2 rounded-lg border bg-card px-3 py-2">
          <span className="min-w-0 flex-1 break-all font-mono text-code">{url}</span>
          <CopyButton text={url} label="Copy" aria-label={`Copy ${url}`} />
        </div>
      ))}
    </div>
  );
}

/**
 * The package needs the app's application ID, so it is offered once that is saved. It is requested through the scope's client like the page's
 * changes, since issuing it can raise its version, so a refusal shows under the button instead of being saved as the file.
 */
function PackageDownload({ app }: { app: BrowserTeamsApp }) {
  const scope = useSecurityScope();
  const download = useMutation({
    mutationFn: () =>
      scope.run(async (signal) => {
        const pending = browserTeamsAppPackage({
          client: scope.client,
          signal,
          headers: scope.headers,
          path: { appId: app.summary.appId },
          parseAs: 'blob',
        });
        const blob = (await responseData(pending)) as Blob;
        return { blob, fileName: attachmentName((await pending).response, 'corfedo-teams.zip') };
      }),
    onSuccess: ({ blob, fileName }) => saveFile(blob, fileName),
  });
  if (!app.summary.applicationId) return <p className="text-muted-foreground">Available once the application ID is saved.</p>;
  // A deployment app that is no longer configured has no package.
  if (app.summary.kind === 'Deployment' && app.summary.status === 'Disabled')
    return <p className="text-muted-foreground">Available again once the app is configured.</p>;
  return (
    <div className="grid gap-2">
      <Button type="button" variant="outline" className="w-fit" disabled={download.isPending} onClick={() => download.mutate()}>
        {download.isPending ? <Loader2Icon className="animate-spin" aria-hidden="true" /> : <DownloadIcon aria-hidden="true" />}Download app
        package
      </Button>
      {download.isError && <Failure className="my-0" error={download.error} title="The app package was not downloaded" />}
    </div>
  );
}

/** The app's latest token request, or that none was made yet; a failure says what to do. */
function CheckRow({ app }: { app: BrowserTeamsApp }) {
  const outcome = checkOutcome(app.check);
  const at = (time: string) => (
    <time dateTime={time} title={formatDateTime(time)} className="text-muted-foreground">
      {' '}
      · {ago(time)}
    </time>
  );
  let value: ReactNode;
  if (outcome?.ok) value = <span className="text-foreground">Credentials accepted{at(outcome.at)}</span>;
  else if (outcome) {
    const failure = tokenFailure(outcome.code);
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
  } else value = 'Not checked yet. Save the credentials to check them with Microsoft.';
  return <SettingRow name="Microsoft" value={value} />;
}

function Registration({ app }: { app: BrowserTeamsApp }) {
  return (
    <SettingRows>
      <SettingRow
        name="Messaging endpoint"
        value={<span className="break-all font-mono text-code">{app.messagingEndpoint}</span>}
        action={<CopyButton text={app.messagingEndpoint} label="Copy" aria-label="Copy the messaging endpoint" />}
      />
      <SettingRow
        name="Redirect URLs"
        value={
          <span className="grid gap-1">
            {[app.consentRedirectUrl, app.forwardedConsentRedirectUrl, app.linkRedirectUrl].map((url) => (
              <span key={url} className="flex items-start justify-between gap-2">
                <span className="min-w-0 break-all font-mono text-code">{url}</span>
                <CopyButton text={url} label="Copy" aria-label={`Copy ${url}`} />
              </span>
            ))}
          </span>
        }
      />
    </SettingRows>
  );
}

function CredentialRows({ app }: { app: BrowserTeamsApp }) {
  return (
    <SettingRows>
      <SettingRow name="Application (client) ID" value={<span className="font-mono text-code">{app.summary.applicationId}</span>} />
      <SettingRow name="Directory (tenant) ID" value={<span className="font-mono text-code">{app.homeTenantId}</span>} />
      <SettingRow name={app.credential === 'Certificate' ? 'Certificate' : 'Client secret'} value={app.credential ? 'Set' : 'Not set'} />
    </SettingRows>
  );
}

function CredentialsDialog({ app, onClose }: { app: BrowserTeamsApp; onClose: SettingDialogClose }) {
  const write = useWriteAction('IntegrationsWrite');
  const credentials = useCredentials(app, () => onClose('saved'));
  return (
    <SettingDialog
      title="Replace credentials"
      description="From the app’s Overview page in Microsoft Entra. Microsoft recommends a certificate. A saved certificate or secret is kept unless you enter a new one."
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

/** The credentials step's form, saved from the step itself; saving checks them with Microsoft. */
function CredentialsForm({ app }: { app: BrowserTeamsApp }) {
  const write = useWriteAction('IntegrationsWrite');
  const { save, submit, fields } = useCredentials(app, () => undefined);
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
          {save.isPending ? 'Checking the credentials with Microsoft…' : 'Save credentials'}
        </WriteButton>
      </div>
    </form>
  );
}

type Credentials = {
  applicationId: string;
  homeTenantId: string;
  type: BrowserTeamsCredential;
  secret: string;
  certificate?: { name: string; base64: string };
  password: string;
};

const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The app's Entra identity and write-only credential as entered, and their save: a saved credential is kept unless a new one is entered. */
function useCredentials(app: BrowserTeamsApp, onSaved: () => void) {
  const scope = useSecurityScope();
  const store = useStore();
  const { summary } = app;
  const [values, setValues] = useState<Credentials>(() => ({
    applicationId: summary.applicationId ?? '',
    homeTenantId: app.homeTenantId ?? '',
    type: app.credential ?? 'Certificate',
    secret: '',
    password: '',
  }));
  const [attempted, setAttempted] = useState(false);
  const save = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetTeamsAppCredentials({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { appId: summary.appId },
            body: {
              expectedRevision: summary.revision,
              applicationId: values.applicationId.trim(),
              homeTenantId: values.homeTenantId.trim(),
              clientSecret: values.type === 'Secret' ? values.secret.trim() || null : null,
              certificate: values.type === 'Certificate' ? (values.certificate?.base64 ?? null) : null,
              certificatePassword: values.type === 'Certificate' && values.certificate ? values.password || null : null,
            },
          }),
        ),
      ),
    onSuccess: (result) => {
      store(result);
      setValues((current) => ({ ...current, secret: '', certificate: undefined, password: '' }));
      onSaved();
    },
  });
  // A credential of the other type replaces the saved one, so it must be entered.
  const kept = app.credential === values.type;
  const missing: keyof Credentials | undefined = !guid.test(values.applicationId.trim())
    ? 'applicationId'
    : !guid.test(values.homeTenantId.trim())
      ? 'homeTenantId'
      : values.type === 'Secret' && !kept && !values.secret.trim()
        ? 'secret'
        : values.type === 'Certificate' && !kept && !values.certificate
          ? 'certificate'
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
  app: BrowserTeamsApp;
  values: Credentials;
  onChange: (next: Partial<Credentials>) => void;
  /** The first field still needed, once a save was attempted. */
  invalid?: keyof Credentials;
}) {
  const id = useId();
  const file = useRef<HTMLInputElement>(null);
  const error = (field: keyof Credentials, text: string) => (invalid === field ? text : undefined);
  const kept = app.credential === values.type ? 'Saved. Leave empty to keep it.' : undefined;
  const choose = (chosen: File | undefined) =>
    chosen &&
    void chosen.arrayBuffer().then((bytes) => {
      let binary = '';
      for (const byte of new Uint8Array(bytes)) binary += String.fromCharCode(byte);
      onChange({ certificate: { name: chosen.name, base64: btoa(binary) } });
    });
  return (
    <>
      <Field id={`${id}-application`} label="Application (client) ID" error={error('applicationId', 'Enter the application (client) ID.')}>
        <Input
          id={`${id}-application`}
          value={values.applicationId}
          onChange={(event) => onChange({ applicationId: event.target.value })}
          autoComplete="off"
          spellCheck={false}
          aria-invalid={invalid === 'applicationId'}
          className="max-w-[30rem] font-mono text-code"
        />
      </Field>
      <Field id={`${id}-tenant`} label="Directory (tenant) ID" error={error('homeTenantId', 'Enter the directory (tenant) ID.')}>
        <Input
          id={`${id}-tenant`}
          value={values.homeTenantId}
          onChange={(event) => onChange({ homeTenantId: event.target.value })}
          autoComplete="off"
          spellCheck={false}
          aria-invalid={invalid === 'homeTenantId'}
          className="max-w-[30rem] font-mono text-code"
        />
      </Field>
      <RadioGroup
        value={values.type}
        onValueChange={(value) => onChange({ type: value as BrowserTeamsCredential })}
        aria-label="Credential"
        className="flex flex-wrap gap-x-6 gap-y-2"
      >
        <div className="flex items-center gap-2">
          <RadioGroupItem id={`${id}-certificate-type`} value="Certificate" />
          <Label htmlFor={`${id}-certificate-type`} className="font-normal">
            Certificate
          </Label>
        </div>
        <div className="flex items-center gap-2">
          <RadioGroupItem id={`${id}-secret-type`} value="Secret" />
          <Label htmlFor={`${id}-secret-type`} className="font-normal">
            Client secret
          </Label>
        </div>
      </RadioGroup>
      {values.type === 'Secret' ? (
        <Field id={`${id}-secret`} label="Client secret" hint={kept} error={error('secret', 'Enter the client secret.')}>
          <Input
            id={`${id}-secret`}
            type="password"
            value={values.secret}
            onChange={(event) => onChange({ secret: event.target.value })}
            autoComplete="off"
            aria-invalid={invalid === 'secret'}
            aria-describedby={kept ? `${id}-secret-hint` : undefined}
            className="max-w-[30rem]"
          />
        </Field>
      ) : (
        <>
          <Field
            id={`${id}-certificate`}
            label="Certificate"
            error={error('certificate', 'Choose the certificate file.')}
            hint={kept ?? 'A PFX file, or PEM with its private key. The certificate you uploaded to the app in Microsoft Entra.'}
          >
            <div className="flex flex-wrap items-center gap-3">
              {/* The button opens the hidden file input, so the field has one focus stop that carries its label, hint and error. */}
              <input
                ref={file}
                type="file"
                accept=".pfx,.p12,.pem,application/x-pkcs12,application/x-pem-file"
                className="sr-only"
                tabIndex={-1}
                aria-hidden="true"
                onChange={(event) => choose(event.target.files?.[0])}
              />
              <Button
                id={`${id}-certificate`}
                type="button"
                variant="outline"
                onClick={() => file.current?.click()}
                aria-describedby={`${id}-certificate-hint`}
                aria-invalid={invalid === 'certificate'}
              >
                <FileKeyIcon aria-hidden="true" />
                {values.certificate ? 'Choose another file' : 'Choose certificate file'}
              </Button>
              {values.certificate && <span className="break-all text-muted-foreground">{values.certificate.name}</span>}
            </div>
          </Field>
          {values.certificate && (
            <Field id={`${id}-password`} label="Certificate password" hint="Only for a file with a password.">
              <Input
                id={`${id}-password`}
                type="password"
                value={values.password}
                onChange={(event) => onChange({ password: event.target.value })}
                autoComplete="off"
                aria-describedby={`${id}-password-hint`}
                className="max-w-[30rem]"
              />
            </Field>
          )}
        </>
      )}
    </>
  );
}

function Disable({ app, onClose }: { app: BrowserTeamsApp; onClose: () => void }) {
  const write = useWriteAction('IntegrationsWrite');
  const scope = useSecurityScope();
  const store = useStore();
  const disable = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetTeamsAppEnabled({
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
      description={<p>People get no answers from it, and answers in progress stop. Enable it again to continue.</p>}
      pending={disable.isPending}
      error={disable.error ?? undefined}
      errorTitle="The app was not disabled"
      onConfirm={() => disable.mutate()}
      onClose={onClose}
    />
  );
}
