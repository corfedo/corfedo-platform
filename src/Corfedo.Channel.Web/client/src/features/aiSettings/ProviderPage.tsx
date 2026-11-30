import { Fragment, useId, useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { EllipsisIcon, PlusIcon, Trash2Icon } from 'lucide-react';
import {
  browserChangeAiProvider,
  browserDeleteAiProvider,
  browserSetAiProviderModelLimits,
  browserSetAiProviderPrices,
  browserTestAiProvider,
  type BrowserAiManagedProfile,
  type BrowserAiModelLimits,
  type BrowserAiProviderTestFailure,
  type BrowserAiModelPriceTier,
  type BrowserAiModelPrices,
  type BrowserAiProvider,
  type BrowserAiProviderChange,
} from '../../api/generated';
import { nameFailure, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { WriteButton, WriteMenuItem } from '../../components/corfedo/WriteButton';
import { useHandoff } from '../../app/handoff';
import { Callout, Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { DataTable } from '../../components/corfedo/DataTable';
import { useDialog } from '../../components/corfedo/dialogs';
import { DialogSetting, SettingDialog, SettingRow, SettingRows, type SettingDialogClose } from '../../components/corfedo/SettingRows';
import { ago, formatDateTime } from '../../lib/time';
import { Field } from '../connect/ApiKeyForm';
import { ProviderIcon } from './AddProviderPages';
import {
  amountFormat,
  credentialNoun,
  credentialShort,
  credentialTypeLabels,
  defaultLimitsText,
  formatCount,
  limitsText,
  modelRows,
  modelsStale,
  parseAmount,
  parseLimits,
  listsModels,
  profilesUsing,
  protocolLabels,
  providerEndpoint,
  providerProtocols,
  providerState,
  testFailureText,
  tierText,
  unlistedModels,
  type LimitsDraft,
  type ModelRow,
} from './model';
import { CredentialFields, credentialInput, emptyCredential } from './CredentialFields';
import { aiSettingsKeys, managedProfilesQuery, providersQuery, refreshAiSettings } from './queries';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { Input } from '@/components/ui/input';

const trail = (
  <Link to="/settings/ai/providers" className="hover:underline">
    Providers
  </Link>
);

type Panel =
  | { kind: 'edit' | 'key' | 'disable' | 'delete' }
  | { kind: 'price' | 'limits'; model?: string }
  | { kind: 'remove-price' | 'remove-limits'; model: string };

export function ProviderPage({ providerId }: { providerId: string }) {
  const scope = useSecurityScope();
  const query = useQuery(providersQuery(scope));
  const provider = query.data?.providers.find((item) => item.providerConnectionId === providerId);
  if (query.isPending)
    return (
      <>
        <PageTitle title="Provider" trail={trail} />
        <Loading>Loading provider…</Loading>
      </>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title="Provider" trail={trail} />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  if (!provider)
    return (
      <>
        <PageTitle title="Provider" trail={trail} />
        <p className="text-muted-foreground">This provider does not exist.</p>
      </>
    );
  return <Provider provider={provider} />;
}

/** Writes the provider the server returned into the list, so the page shows it without waiting for the reload. */
function useStore() {
  const scope = useSecurityScope();
  return (saved: BrowserAiProvider) => {
    scope.queries.setQueryData(
      aiSettingsKeys.providers(scope),
      (current: { providers: BrowserAiProvider[] } | undefined) =>
        current && {
          providers: current.providers.map((item) => (item.providerConnectionId === saved.providerConnectionId ? saved : item)),
        },
    );
    refreshAiSettings(scope);
  };
}

function Provider({ provider }: { provider: BrowserAiProvider }) {
  const scope = useSecurityScope();
  const store = useStore();
  const profiles = useQuery(managedProfilesQuery(scope));
  const dialog = useDialog<Panel>();
  const { shown: panel, close } = dialog;
  const write = useWriteAction();
  // Save and test on the setup page opens this page once with its outcome, which stands until the provider is changed.
  const [addedRevision] = useState(provider.revision);
  const added = useHandoff('providerAdded') === provider.providerConnectionId && provider.revision === addedRevision;
  const test = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserTestAiProvider({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { providerConnectionId: provider.providerConnectionId },
          }),
        ),
      ),
    onSuccess: store,
  });
  const enable = useChange(provider, () => undefined);
  const state = providerState(provider);
  const failure = provider.lastTest?.failure;
  const rows = modelRows(provider);
  const users = profiles.data && profilesUsing(profiles.data.profiles, provider.providerConnectionId);
  const replace = `Replace ${credentialNoun(provider.kind)}`;
  const short = credentialShort(provider.credentialType);
  // The callout's one action is the fix for the failure: a new credential, another test, or for a blocked address a new endpoint where it has one.
  const calloutAction = (failure: BrowserAiProviderTestFailure) => {
    const outline = 'border-current bg-transparent';
    if (failure === 'RejectedCredential')
      return (
        <Button variant="outline" className={outline} onClick={() => dialog.open({ kind: 'key' })}>
          {replace}
        </Button>
      );
    if (failure === 'Blocked')
      return (
        provider.kind === 'OpenAiCompatible' && (
          <Button variant="outline" className={outline} onClick={() => dialog.open({ kind: 'edit' })}>
            Edit
          </Button>
        )
      );
    return (
      <WriteButton action={write} variant="outline" className={outline} disabled={test.isPending} onClick={() => test.mutate()}>
        {test.isPending ? 'Testing…' : 'Test again'}
      </WriteButton>
    );
  };
  return (
    <div className="max-w-3xl">
      <PageTitle
        title={provider.name}
        page={`${provider.name} · Providers`}
        trail={trail}
        icon={<ProviderIcon kind={provider.kind} />}
        badges={
          <Badge variant={state.tone === 'warning' ? 'warning' : state.tone === 'success' ? 'success' : 'default'}>{state.label}</Badge>
        }
        actions={
          <>
            <WriteButton action={write} variant="outline" disabled={test.isPending} onClick={() => test.mutate()}>
              {test.isPending ? 'Testing…' : 'Test'}
            </WriteButton>
            <DropdownMenu>
              <DropdownMenuTrigger asChild>
                <Button variant="ghost" size="icon" aria-label={`More actions for ${provider.name}`}>
                  <EllipsisIcon />
                </Button>
              </DropdownMenuTrigger>
              <DropdownMenuContent align="end" onCloseAutoFocus={dialog.menuClosed}>
                <DropdownMenuItem onSelect={() => dialog.choose({ kind: 'edit' })}>Edit</DropdownMenuItem>
                {provider.enabled ? (
                  <DropdownMenuItem onSelect={() => dialog.choose({ kind: 'disable' })}>Disable</DropdownMenuItem>
                ) : (
                  <WriteMenuItem action={write} onSelect={() => enable.mutate({ enabled: true })}>
                    Enable
                  </WriteMenuItem>
                )}
              </DropdownMenuContent>
            </DropdownMenu>
          </>
        }
      >
        <span className="break-all font-mono text-code">{providerEndpoint(provider)}</span>
      </PageTitle>
      {test.isError && <Failure error={test.error} title="The test did not run" />}
      {enable.isError && <Failure error={enable.error} title="The provider was not enabled" />}
      {provider.enabled && failure ? (
        <Callout
          tone="warning"
          className="mb-8"
          title={failure === 'RejectedCredential' ? `The last test rejected this ${short}.` : 'The last test failed.'}
          action={calloutAction(failure)}
        >
          {failure !== 'RejectedCredential' && `${testFailureText(failure, provider.credentialType)} `}Profiles still try to use this
          provider.
        </Callout>
      ) : (
        added && (
          <Callout
            tone="success"
            className="mb-8"
            title={
              !provider.lastTest
                ? 'Provider added.'
                : listsModels(provider.kind)
                  ? `Provider added. The test listed ${plural(provider.models.length, 'model', 'models')}.`
                  : `Provider added. The test accepted the ${short}.`
            }
            action={
              provider.lastTest && (
                <Button asChild>
                  <Link to="/settings/ai/profiles/new">Create profile</Link>
                </Button>
              )
            }
          >
            {provider.lastTest
              ? 'Create a profile so members can ask questions with it.'
              : listsModels(provider.kind)
                ? 'Test it to list its models.'
                : 'Test it to check the credential.'}
          </Callout>
        )
      )}

      <Section title="Connection">
        <SettingRows>
          <SettingRow
            name="Last test"
            value={
              !provider.lastTest
                ? `Not tested since the ${short} or endpoint was set.`
                : `${formatDateTime(provider.lastTest.testedAt)} · ${
                    failure
                      ? testFailureText(failure, provider.credentialType)
                      : listsModels(provider.kind)
                        ? `The ${short} was accepted and ${plural(provider.models.length, 'model was', 'models were')} listed.`
                        : `The ${short} was accepted.`
                  }`
            }
          />
          <DialogSetting
            name="Name"
            action="Rename"
            label="Rename provider"
            writable
            value={<span className="text-foreground">{provider.name}</span>}
            dialog={(close) => <Rename provider={provider} onClose={close} />}
          />
          {providerProtocols[provider.kind].length > 1 && <SettingRow name="Models" value={protocolLabels[provider.protocol].label} />}
          <DialogSetting
            name={credentialTypeLabels[provider.credentialType]}
            value="Saved. It is never shown again."
            action="Replace"
            label={replace}
            writable
            dialog={(close) => <ReplaceCredential provider={provider} onClose={close} />}
          />
          <SettingRow
            name="Used by"
            value={
              !users ? (
                profiles.isError ? (
                  'The profiles could not be loaded.'
                ) : (
                  'Loading profiles…'
                )
              ) : users.length === 0 ? (
                'No profile yet'
              ) : (
                <ProfileLinks profiles={users} marked />
              )
            }
          />
        </SettingRows>
      </Section>

      <Section
        title="Models, limits and prices"
        description={`${modelsNote(provider)} Models without limits run with ${defaultLimitsText}.`}
        actions={
          <div className="flex flex-wrap gap-2">
            <Button variant="outline" size="sm" onClick={() => dialog.open({ kind: 'limits' })}>
              <PlusIcon aria-hidden="true" />
              Add limits
            </Button>
            <Button variant="outline" size="sm" onClick={() => dialog.open({ kind: 'price' })}>
              <PlusIcon aria-hidden="true" />
              Add price
            </Button>
          </div>
        }
      >
        <DataTable
          caption={`Models of ${provider.name}`}
          rows={rows}
          rowKey={(row) => row.model}
          empty={unlistedModels[provider.kind]?.empty ?? 'No models yet. They are listed after a test passes.'}
          columns={[
            {
              header: 'Model',
              type: 'mono',
              primary: true,
              wrap: true,
              cell: (row) => (
                <span className="inline-flex flex-wrap items-center gap-x-2 gap-y-1">
                  {row.model}
                  {!row.listed && <Badge variant="warning">Not listed by the provider</Badge>}
                </span>
              ),
            },
            {
              header: 'Limits',
              wrap: true,
              cell: (row) =>
                row.limits ? (
                  <span className="tabular">{limitsText(row.limits)}</span>
                ) : (
                  <span className="text-muted-foreground">Not set</span>
                ),
            },
            {
              header: 'Price per million tokens',
              wrap: true,
              cell: (row) =>
                row.tiers ? (
                  <span className="grid gap-0.5 tabular">
                    {row.tiers.map((tier) => (
                      <span key={tier.fromInputTokens}>{tierText(tier)}</span>
                    ))}
                  </span>
                ) : (
                  <span className="text-muted-foreground">No price</span>
                ),
            },
            {
              header: 'Actions',
              type: 'actions',
              cell: (row) => <ModelActions row={row} onMenuClosed={dialog.menuClosed} choose={dialog.choose} />,
            },
          ]}
        />
      </Section>

      <section className="mt-8 border-t pt-8">
        <h2 className="mb-3 text-base font-semibold">Delete provider</h2>
        {/* Delete is blocked only by profiles the loaded list names; the server decides in every case. */}
        <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
          <Button
            variant="destructive"
            className="w-fit"
            disabled={!!users?.length}
            aria-describedby={users?.length ? 'provider-delete-reason' : undefined}
            onClick={() => dialog.open({ kind: 'delete' })}
          >
            <Trash2Icon aria-hidden="true" />
            Delete provider
          </Button>
          {users?.length ? (
            <p id="provider-delete-reason">
              <ProfileLinks profiles={users} /> {users.length === 1 ? 'uses' : 'use'} it. Move them to another provider first.
            </p>
          ) : (
            <p className="text-muted-foreground">
              Removes the {credentialNoun(provider.kind)}, model limits and prices. Runs that used it keep their record.
            </p>
          )}
        </div>
      </section>

      {panel?.kind === 'edit' && <EditProvider provider={provider} onClose={close} />}
      {panel?.kind === 'key' && <ReplaceCredential provider={provider} onClose={close} />}
      {panel?.kind === 'disable' && <Disable provider={provider} onClose={close} />}
      {panel?.kind === 'delete' && <DeleteProvider provider={provider} onClose={close} />}
      {panel?.kind === 'price' && <PriceDialog provider={provider} model={panel.model} onClose={close} />}
      {panel?.kind === 'remove-price' && <RemovePrice provider={provider} model={panel.model} onClose={close} />}
      {panel?.kind === 'limits' && <LimitsDialog provider={provider} model={panel.model} onClose={close} />}
      {panel?.kind === 'remove-limits' && <RemoveLimits provider={provider} model={panel.model} onClose={close} />}
    </div>
  );
}

const plural = (count: number, one: string, many: string) => `${formatCount(count)} ${count === 1 ? one : many}`;

/** Profiles as links in a sentence ("Everyday and Deep review"); `marked` notes the default. */
function ProfileLinks({ profiles, marked }: { profiles: BrowserAiManagedProfile[]; marked?: boolean }) {
  return (
    <>
      {profiles.map((profile, index) => (
        <Fragment key={profile.profileId}>
          {index > 0 && (marked ? ', ' : index === profiles.length - 1 ? ' and ' : ', ')}
          <Link to="/settings/ai/profiles/$profileId" params={{ profileId: profile.profileId }} className="link">
            {profile.name}
          </Link>
          {marked && profile.isDefault && <span className="text-muted-foreground"> (default)</span>}
        </Fragment>
      ))}
    </>
  );
}

function Rename({ provider, onClose }: { provider: BrowserAiProvider; onClose: SettingDialogClose }) {
  const write = useWriteAction();
  const id = useId();
  const [name, setName] = useState(provider.name);
  const change = useChange(provider, () => onClose('saved'));
  const trimmed = name.trim();
  const failure = nameFailure(change.error);
  const nameError = !trimmed ? 'Enter a name.' : failure.name;
  return (
    <SettingDialog
      title="Rename provider"
      action="Save"
      write={write}
      ready={trimmed !== '' && trimmed !== provider.name}
      pending={change.isPending}
      error={failure.other}
      errorTitle="The name was not saved"
      onSubmit={() => change.mutate({ name: trimmed })}
      onClose={onClose}
    >
      <Field id={`${id}-name`} label="Name" error={nameError}>
        <Input
          id={`${id}-name`}
          value={name}
          onChange={(event) => setName(event.target.value)}
          maxLength={200}
          autoComplete="off"
          autoFocus
          className="max-w-[20rem]"
          aria-invalid={!!nameError}
        />
      </Field>
    </SettingDialog>
  );
}

function modelsNote(provider: BrowserAiProvider) {
  const unlisted = unlistedModels[provider.kind];
  if (unlisted) return `${unlisted.note} Prices are what this workspace pays, and spending limits need them.`;
  if (!provider.modelsListedAt)
    return 'Test the provider to list its models. Prices are what this workspace pays, and spending limits need them.';
  const listed = `Listed by the provider ${ago(provider.modelsListedAt)}.`;
  if (modelsStale(provider)) return `${listed} The last test failed, so the list may be out of date.`;
  return provider.modelsTruncated ? `${listed} The provider offers more models than are shown.` : listed;
}

function ModelActions({ row, choose, onMenuClosed }: { row: ModelRow; choose: (panel: Panel) => void; onMenuClosed: () => void }) {
  const model = row.model;
  return (
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <Button variant="ghost" size="icon" aria-label={`Actions for ${model}`}>
          <EllipsisIcon />
        </Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end" onCloseAutoFocus={onMenuClosed}>
        <DropdownMenuItem onSelect={() => choose({ kind: 'limits', model })}>
          {row.limits ? 'Change limits' : 'Set limits'}
        </DropdownMenuItem>
        {row.limits && <DropdownMenuItem onSelect={() => choose({ kind: 'remove-limits', model })}>Remove limits</DropdownMenuItem>}
        <DropdownMenuSeparator />
        <DropdownMenuItem onSelect={() => choose({ kind: 'price', model })}>{row.tiers ? 'Change price' : 'Set price'}</DropdownMenuItem>
        {row.tiers && <DropdownMenuItem onSelect={() => choose({ kind: 'remove-price', model })}>Remove price</DropdownMenuItem>}
      </DropdownMenuContent>
    </DropdownMenu>
  );
}

function useChange(provider: BrowserAiProvider, onSaved: () => void) {
  const scope = useSecurityScope();
  const store = useStore();
  return useMutation({
    mutationFn: (next: Partial<BrowserAiProviderChange>) =>
      scope.run((signal) =>
        responseData(
          browserChangeAiProvider({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { providerConnectionId: provider.providerConnectionId },
            body: { name: provider.name, enabled: provider.enabled, expectedRevision: provider.revision, ...next },
          }),
        ),
      ),
    onSuccess: (saved) => {
      store(saved);
      onSaved();
    },
  });
}

function EditProvider({ provider, onClose }: { provider: BrowserAiProvider; onClose: () => void }) {
  const write = useWriteAction();
  const id = useId();
  const [name, setName] = useState(provider.name);
  const [baseUrl, setBaseUrl] = useState(provider.settings.openAiCompatible?.baseUrl ?? '');
  const [region, setRegion] = useState(provider.settings.bedrock?.region ?? '');
  const [resource, setResource] = useState(provider.settings.foundry?.resource ?? '');
  const [projectId, setProjectId] = useState(provider.settings.vertex?.projectId ?? '');
  const [location, setLocation] = useState(provider.settings.vertex?.location ?? '');
  const [credential, setCredential] = useState(() => emptyCredential(provider.kind));
  const [attempted, setAttempted] = useState(false);
  const change = useChange(provider, onClose);
  const compatible = provider.kind === 'OpenAiCompatible';
  const bedrock = provider.kind === 'Bedrock';
  const foundry = provider.kind === 'Foundry';
  const vertex = provider.kind === 'Vertex';
  const settings =
    compatible && baseUrl.trim() !== provider.settings.openAiCompatible?.baseUrl
      ? { openAiCompatible: { baseUrl: baseUrl.trim() } }
      : bedrock && region.trim() !== provider.settings.bedrock?.region
        ? { bedrock: { region: region.trim() } }
        : foundry && resource.trim() !== provider.settings.foundry?.resource
          ? { foundry: { resource: resource.trim() } }
          : vertex && (projectId.trim() !== provider.settings.vertex?.projectId || location.trim() !== provider.settings.vertex?.location)
            ? { vertex: { projectId: projectId.trim(), location: location.trim() } }
            : undefined;
  const failure = nameFailure(change.error);
  const nameError = attempted && !name.trim() ? 'Enter a name.' : failure.name;
  const submit = () => {
    setAttempted(true);
    const input = credentialInput(credential);
    if (!name.trim() || (settings && !input)) return;
    change.mutate(settings ? { name: name.trim(), settings, credential: input } : { name: name.trim() });
  };
  return (
    <SettingDialog
      title="Edit provider"
      action="Save"
      write={write}
      pending={change.isPending}
      error={failure.other}
      errorTitle="The provider was not saved"
      onSubmit={submit}
      onClose={onClose}
      description={
        bedrock
          ? 'A new Region needs the credential again, which is only sent to the Region it was entered for.'
          : foundry
            ? 'A new resource needs the credential again, which is only sent to the resource it was entered for.'
            : vertex
              ? 'A new project or location needs the service account key again, which is only used for the project and location it was entered for.'
              : 'A new endpoint needs the API key again, which is only sent to the endpoint it was entered for.'
      }
    >
      <Field id={`${id}-name`} label="Name" error={nameError}>
        <Input
          id={`${id}-name`}
          value={name}
          onChange={(event) => setName(event.target.value)}
          maxLength={200}
          autoComplete="off"
          aria-invalid={!!nameError}
        />
      </Field>
      {compatible && (
        <Field id={`${id}-url`} label="Base URL">
          <Input
            id={`${id}-url`}
            type="url"
            value={baseUrl}
            onChange={(event) => setBaseUrl(event.target.value)}
            spellCheck={false}
            autoComplete="off"
            className="font-mono text-code"
          />
        </Field>
      )}
      {bedrock && (
        <Field id={`${id}-region`} label="Region">
          <Input
            id={`${id}-region`}
            value={region}
            onChange={(event) => setRegion(event.target.value)}
            spellCheck={false}
            autoComplete="off"
            className="font-mono text-code"
          />
        </Field>
      )}
      {vertex && (
        <>
          <Field id={`${id}-project`} label="Project ID">
            <Input
              id={`${id}-project`}
              value={projectId}
              onChange={(event) => setProjectId(event.target.value)}
              spellCheck={false}
              autoComplete="off"
              className="font-mono text-code"
            />
          </Field>
          <Field id={`${id}-location`} label="Location">
            <Input
              id={`${id}-location`}
              value={location}
              onChange={(event) => setLocation(event.target.value)}
              spellCheck={false}
              autoComplete="off"
              className="font-mono text-code"
            />
          </Field>
        </>
      )}
      {foundry && (
        <Field id={`${id}-resource`} label="Resource">
          <Input
            id={`${id}-resource`}
            value={resource}
            onChange={(event) => setResource(event.target.value)}
            spellCheck={false}
            autoComplete="off"
            className="font-mono text-code"
          />
        </Field>
      )}
      {settings && <CredentialFields id={id} kind={provider.kind} draft={credential} onChange={setCredential} attempted={attempted} />}
    </SettingDialog>
  );
}

/** Replaces the credential as a whole; a provider that accepts several types may switch to another. */
function ReplaceCredential({ provider, onClose }: { provider: BrowserAiProvider; onClose: SettingDialogClose }) {
  const write = useWriteAction();
  const id = useId();
  const [credential, setCredential] = useState(() => ({ ...emptyCredential(provider.kind), type: provider.credentialType }));
  const [attempted, setAttempted] = useState(false);
  const change = useChange(provider, () => onClose('saved'));
  const noun = credentialNoun(provider.kind);
  const short = noun === 'API key' ? 'key' : noun;
  const submit = () => {
    setAttempted(true);
    const input = credentialInput(credential);
    if (input) change.mutate({ credential: input });
  };
  return (
    <SettingDialog
      title={`Replace ${noun}`}
      description={`New runs use the new ${short}. Test the provider again afterwards.`}
      action={`Replace ${short}`}
      pendingAction="Replacing…"
      write={write}
      pending={change.isPending}
      error={change.error}
      errorTitle={`The ${short} was not replaced`}
      onSubmit={submit}
      onClose={onClose}
    >
      <CredentialFields id={id} kind={provider.kind} draft={credential} onChange={setCredential} attempted={attempted} />
    </SettingDialog>
  );
}

function Disable({ provider, onClose }: { provider: BrowserAiProvider; onClose: () => void }) {
  const write = useWriteAction();
  const change = useChange(provider, onClose);
  return (
    <ConfirmDialog
      write={write}
      title={`Disable ${provider.name}?`}
      destructive
      action="Disable"
      pendingAction="Disabling…"
      description={
        <p>Profiles that use this provider cannot answer until it is enabled again. Answers in progress stop at their next step.</p>
      }
      pending={change.isPending}
      error={change.error ?? undefined}
      errorTitle="The provider was not disabled"
      onConfirm={() => change.mutate({ enabled: false })}
      onClose={onClose}
    />
  );
}

function DeleteProvider({ provider, onClose }: { provider: BrowserAiProvider; onClose: () => void }) {
  const write = useWriteAction();
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const remove = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserDeleteAiProvider({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { providerConnectionId: provider.providerConnectionId },
            body: { expectedRevision: provider.revision },
          }),
        ),
      ),
    onSuccess: () => {
      // The list opens without the deleted provider instead of showing it until the refetch completes.
      scope.queries.setQueryData(
        providersQuery(scope).queryKey,
        (data) =>
          data && { ...data, providers: data.providers.filter((item) => item.providerConnectionId !== provider.providerConnectionId) },
      );
      refreshAiSettings(scope);
      void navigate({ to: '/settings/ai/providers' });
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Delete ${provider.name}?`}
      destructive
      action="Delete provider"
      pendingAction="Deleting…"
      description={<p>The {credentialNoun(provider.kind)}, model limits and prices are removed. This cannot be undone.</p>}
      pending={remove.isPending}
      error={remove.error ?? undefined}
      errorTitle="The provider was not deleted"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}

function usePrices(provider: BrowserAiProvider, onSaved: () => void) {
  const scope = useSecurityScope();
  const store = useStore();
  return useMutation({
    mutationFn: (prices: BrowserAiModelPrices[]) =>
      scope.run((signal) =>
        responseData(
          browserSetAiProviderPrices({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { providerConnectionId: provider.providerConnectionId },
            body: { prices, expectedRevision: provider.revision },
          }),
        ),
      ),
    onSuccess: (saved) => {
      store(saved);
      onSaved();
    },
  });
}

function RemovePrice({ provider, model, onClose }: { provider: BrowserAiProvider; model: string; onClose: () => void }) {
  const write = useWriteAction();
  const save = usePrices(provider, onClose);
  return (
    <ConfirmDialog
      write={write}
      title={`Remove the price of ${model}?`}
      destructive
      action="Remove price"
      pendingAction="Removing…"
      description={<p>Spending limits and cost caps cannot be used while a profile selects a model without a price.</p>}
      pending={save.isPending}
      error={save.error ?? undefined}
      errorTitle="The price was not removed"
      onConfirm={() => save.mutate(provider.prices.filter((item) => item.model !== model))}
      onClose={onClose}
    />
  );
}

type TierDraft = Record<
  'fromInputTokens' | 'inputPerMillion' | 'outputPerMillion' | 'cacheReadPerMillion' | 'cacheWritePerMillion' | 'reasoningPerMillion',
  string
>;
const rateFields = [
  ['inputPerMillion', 'Input'],
  ['outputPerMillion', 'Output'],
  ['cacheReadPerMillion', 'Cache read'],
  ['cacheWritePerMillion', 'Cache write'],
  ['reasoningPerMillion', 'Reasoning'],
] as const;
const draft = (tier?: BrowserAiModelPriceTier): TierDraft => ({
  fromInputTokens: String(tier?.fromInputTokens ?? 0),
  inputPerMillion: tier ? String(tier.inputPerMillion) : '',
  outputPerMillion: tier ? String(tier.outputPerMillion) : '',
  cacheReadPerMillion: String(tier?.cacheReadPerMillion ?? 0),
  cacheWritePerMillion: String(tier?.cacheWritePerMillion ?? 0),
  reasoningPerMillion: String(tier?.reasoningPerMillion ?? 0),
});

/** The tiers as entered, or why they cannot be saved. */
function parseTiers(tiers: TierDraft[]): BrowserAiModelPriceTier[] | string {
  const parsed: BrowserAiModelPriceTier[] = [];
  for (const [index, tier] of tiers.entries()) {
    const from = index === 0 ? 0 : /^\d+$/.test(tier.fromInputTokens.trim()) ? Number(tier.fromInputTokens.trim()) : NaN;
    if (!Number.isSafeInteger(from) || (index > 0 && from <= Number(parsed[index - 1].fromInputTokens)))
      return 'Each later tier starts at more input tokens than the one before.';
    const rates = rateFields.map(([field]) => parseAmount(tier[field]));
    if (rates.some((rate) => rate === undefined)) return amountFormat;
    if (rates[0] === null || rates[1] === null) return 'Enter the input and output prices.';
    const [input, output, cacheRead, cacheWrite, reasoning] = rates.map((rate) => rate ?? 0);
    parsed.push({
      fromInputTokens: from,
      inputPerMillion: input,
      outputPerMillion: output,
      cacheReadPerMillion: cacheRead,
      cacheWritePerMillion: cacheWrite,
      reasoningPerMillion: reasoning,
    });
  }
  return parsed;
}

function PriceDialog({ provider, model, onClose }: { provider: BrowserAiProvider; model?: string; onClose: () => void }) {
  const write = useWriteAction();
  const id = useId();
  const existing = provider.prices.find((item) => item.model === model);
  const [name, setName] = useState(model ?? '');
  const [tiers, setTiers] = useState<TierDraft[]>(() => (existing ? existing.tiers.map(draft) : [draft()]));
  const [problem, setProblem] = useState<string>();
  const save = usePrices(provider, onClose);
  const update = (index: number, field: keyof TierDraft, value: string) =>
    setTiers((current) => current.map((tier, at) => (at === index ? { ...tier, [field]: value } : tier)));
  const submit = () => {
    const target = name.trim();
    if (!target) {
      setProblem('Enter the model ID.');
      return;
    }
    const parsed = parseTiers(tiers);
    if (typeof parsed === 'string') {
      setProblem(parsed);
      return;
    }
    setProblem(undefined);
    save.mutate([...provider.prices.filter((item) => item.model !== target), { model: target, tiers: parsed }]);
  };
  return (
    <SettingDialog
      title={model ? `Price of ${model}` : 'Add price'}
      wide
      action="Save price"
      write={write}
      pending={save.isPending}
      error={save.error}
      errorTitle="The price was not saved"
      onSubmit={submit}
      onClose={onClose}
      description="Dollars per million tokens. A later tier applies to calls whose input reaches its token count."
    >
      {!model && (
        <Field id={`${id}-model`} label="Model ID">
          <Input
            id={`${id}-model`}
            value={name}
            onChange={(event) => setName(event.target.value)}
            list={`${id}-models`}
            spellCheck={false}
            autoComplete="off"
            className="font-mono text-code"
          />
          <datalist id={`${id}-models`}>
            {provider.models.map((item) => (
              <option key={item} value={item} />
            ))}
          </datalist>
        </Field>
      )}
      {tiers.map((tier, index) => (
        <fieldset key={index} className="grid gap-3 rounded-lg border p-3">
          <legend className="px-1 font-medium">{index === 0 ? 'From the first token' : `Tier ${index + 1}`}</legend>
          {index > 0 && (
            <Field id={`${id}-${index}-from`} label="From input tokens">
              <Input
                id={`${id}-${index}-from`}
                inputMode="numeric"
                value={tier.fromInputTokens}
                onChange={(event) => update(index, 'fromInputTokens', event.target.value)}
                className="tabular"
              />
            </Field>
          )}
          <div className="grid grid-cols-2 gap-3 sm:grid-cols-5">
            {rateFields.map(([field, label]) => (
              <Field key={field} id={`${id}-${index}-${field}`} label={label}>
                <Input
                  id={`${id}-${index}-${field}`}
                  inputMode="decimal"
                  value={tier[field]}
                  onChange={(event) => update(index, field, event.target.value)}
                  className="tabular"
                />
              </Field>
            ))}
          </div>
          {index > 0 && (
            <Button
              type="button"
              variant="ghost"
              size="sm"
              className="w-fit"
              onClick={() => setTiers((current) => current.filter((_, at) => at !== index))}
            >
              Remove tier
            </Button>
          )}
        </fieldset>
      ))}
      {tiers.length < 4 && (
        <Button
          type="button"
          variant="outline"
          size="sm"
          className="w-fit"
          onClick={() => setTiers((current) => [...current, { ...draft(), fromInputTokens: '' }])}
        >
          <PlusIcon aria-hidden="true" />
          Add tier
        </Button>
      )}
      {problem && (
        <p role="alert" className="text-danger">
          {problem}
        </p>
      )}
    </SettingDialog>
  );
}

function useLimits(provider: BrowserAiProvider, onSaved: () => void) {
  const scope = useSecurityScope();
  const store = useStore();
  return useMutation({
    mutationFn: (limits: BrowserAiModelLimits[]) =>
      scope.run((signal) =>
        responseData(
          browserSetAiProviderModelLimits({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { providerConnectionId: provider.providerConnectionId },
            body: { limits, expectedRevision: provider.revision },
          }),
        ),
      ),
    onSuccess: (saved) => {
      store(saved);
      onSaved();
    },
  });
}

function RemoveLimits({ provider, model, onClose }: { provider: BrowserAiProvider; model: string; onClose: () => void }) {
  const write = useWriteAction();
  const save = useLimits(provider, onClose);
  return (
    <ConfirmDialog
      write={write}
      title={`Remove the limits of ${model}?`}
      destructive
      action="Remove limits"
      pendingAction="Removing…"
      description={<p>New answers with this model run with {defaultLimitsText}, without replies that follow a JSON Schema.</p>}
      pending={save.isPending}
      error={save.error ?? undefined}
      errorTitle="The limits were not removed"
      onConfirm={() => save.mutate(provider.limits.filter((item) => item.model !== model))}
      onClose={onClose}
    />
  );
}

function LimitsDialog({ provider, model, onClose }: { provider: BrowserAiProvider; model?: string; onClose: () => void }) {
  const write = useWriteAction();
  const id = useId();
  const existing = provider.limits.find((item) => item.model === model);
  const [name, setName] = useState(model ?? '');
  const [limits, setLimits] = useState<LimitsDraft>(() => ({
    contextWindow: existing ? String(existing.contextWindow) : '',
    maximumOutputTokens: existing ? String(existing.maximumOutputTokens) : '',
    structuredOutput: existing?.structuredOutput ?? false,
  }));
  const [problem, setProblem] = useState<string>();
  const save = useLimits(provider, onClose);
  const submit = () => {
    const target = name.trim();
    if (!/^[!-~]+$/.test(target)) {
      setProblem('Enter the model ID without spaces.');
      return;
    }
    const parsed = parseLimits(target, limits);
    if (typeof parsed === 'string') {
      setProblem(parsed);
      return;
    }
    setProblem(undefined);
    save.mutate([...provider.limits.filter((item) => item.model !== target), parsed]);
  };
  return (
    <SettingDialog
      title={model ? `Limits of ${model}` : 'Add limits'}
      action="Save limits"
      write={write}
      pending={save.isPending}
      error={save.error}
      errorTitle="The limits were not saved"
      onSubmit={submit}
      onClose={onClose}
      description={`Use the numbers this provider documents for the model. Without them, Corfedo assumes ${defaultLimitsText}.`}
    >
      {!model && (
        <Field id={`${id}-model`} label="Model ID">
          <Input
            id={`${id}-model`}
            value={name}
            onChange={(event) => setName(event.target.value)}
            list={`${id}-models`}
            spellCheck={false}
            autoComplete="off"
            className="font-mono text-code"
          />
          <datalist id={`${id}-models`}>
            {provider.models.map((item) => (
              <option key={item} value={item} />
            ))}
          </datalist>
        </Field>
      )}
      <div className="grid gap-3 sm:grid-cols-2">
        <Field id={`${id}-context`} label="Context window (tokens)">
          <Input
            id={`${id}-context`}
            inputMode="numeric"
            value={limits.contextWindow}
            className="tabular"
            onChange={(event) => setLimits((current) => ({ ...current, contextWindow: event.target.value }))}
          />
        </Field>
        <Field id={`${id}-output`} label="Longest reply (tokens)">
          <Input
            id={`${id}-output`}
            inputMode="numeric"
            value={limits.maximumOutputTokens}
            className="tabular"
            onChange={(event) => setLimits((current) => ({ ...current, maximumOutputTokens: event.target.value }))}
          />
        </Field>
      </div>
      <label className="flex items-start gap-2">
        <Checkbox
          className="mt-0.5"
          checked={limits.structuredOutput}
          onCheckedChange={(value) => setLimits((current) => ({ ...current, structuredOutput: value === true }))}
        />
        <span>The provider can make this model’s replies follow a JSON Schema</span>
      </label>
      {problem && (
        <p role="alert" className="text-danger">
          {problem}
        </p>
      )}
    </SettingDialog>
  );
}
