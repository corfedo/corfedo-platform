import { useEffect, useId, useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { XIcon } from 'lucide-react';
import {
  browserSetClientPolicy,
  browserSetTenantApiKeyPolicy,
  type BrowserApiKeyPolicy,
  type BrowserChannelAccess,
  type BrowserClientPolicy,
  type BrowserClientPolicySet,
  type BrowserTenantApiKeySetting,
} from '../../api/generated';
import { responseData, revisionChanged } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction, type WriteAction } from '../../app/writeAction';
import type { SecurityScope } from '../../app/security';
import { Callout, Failure, Loading, PageTitle, Section, settingsChanged } from '../../components/Primitives';
import { BrandMark } from '../../components/corfedo/brand/BrandMark';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { CheckboxTiles } from '../../components/corfedo/SelectableTiles';
import {
  DialogSetting,
  SelectSetting,
  SettingDialog,
  SettingRow,
  SettingRows,
  SwitchSetting,
  type SettingDialogClose,
} from '../../components/corfedo/SettingRows';
import { MultiSelect, useDirectorySource, type Choice } from '../access/Selection';
import { apiKeyPolicyQuery, tenantQuery } from '../access/queries';
import { Field } from '../connect/ApiKeyForm';
import { timeSpanDays } from '../connect/policy';
import { connectKeys } from '../connect/queries';
import {
  catalogueMarks,
  channelAccess,
  channelChange,
  checkEditor,
  customClientIds,
  editorBody,
  editorChange,
  editorConflicted,
  excludesCaller,
  followSwitchSave,
  maximumSelectedClients,
  openEditor,
  policyBody,
  selectedCatalogue,
  whoText,
  type Channel,
  type ClientsEditor,
} from './clientAccess';
import { ClientAgent } from './ClientAgents';
import { clientPolicyQuery, settingsKeys } from './queries';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { cn } from '@/lib/utils';

/**
 * `/settings/client-access`: whether the SDKs, the CLI and API keys may connect and for whom, which MCP clients members may sign in and
 * for whom, and whether each channel may ask Corfedo AI.
 */
export function ClientAccessPage() {
  const scope = useSecurityScope();
  const query = useQuery(clientPolicyQuery(scope));
  const tenant = useQuery(tenantQuery(scope)).data;
  const write = useWriteAction('ClientApplicationsWrite');
  const title = <PageTitle title="Client access">Which tools members can connect to {tenant?.name ?? 'this workspace'}.</PageTitle>;
  if (query.isPending)
    return (
      <>
        {title}
        <Loading>Loading client access…</Loading>
      </>
    );
  if (query.isError)
    return (
      <>
        {title}
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  return (
    <div className="max-w-3xl">
      {title}
      <Policy policy={query.data} write={write} />
    </div>
  );
}

type Switch = Channel;

/**
 * The switches and the allowed clients are one policy with one revision. The editor keeps the revision it opened with; a switch saved on
 * this page moves it to the switch's new revision, and any other revision change closes it as a conflict.
 */
function Policy({ policy, write }: { policy: BrowserClientPolicy; write: WriteAction }) {
  const scope = useSecurityScope();
  const writable = offered(write);
  const [confirming, setConfirming] = useState<Switch | null>(null);
  const [editor, setEditor] = useState<ClientsEditor | null>(null);
  const [conflicted, setConflicted] = useState(false);
  const conflict = () => {
    setEditor(null);
    setConfirming(null);
    setConflicted(true);
  };
  const switchSave = useMutation({
    mutationFn: ({ next }: { kind: Switch; next: Partial<BrowserClientPolicySet> }) =>
      scope.run((signal) =>
        responseData(
          browserSetClientPolicy({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: policyBody(policy, next),
          }),
        ),
      ),
    onSuccess: (next) => {
      setEditor((current) => current && followSwitchSave(current, policy.revision, next.revision));
      store(scope, next);
      setConfirming(null);
    },
    onError: (error) => {
      if (revisionChanged(error)) conflict();
    },
  });
  const request = (kind: Switch, next: boolean) => {
    setConflicted(false);
    switchSave.reset();
    if (next) switchSave.mutate({ kind, next: channelChange(kind, 'AllMembers') });
    else setConfirming(kind);
  };
  const open = (kind: Switch) => channelAccess(policy, kind).access !== 'Off';
  // A failed switch shows the failure in its own row; a conflict is said once, above the sections.
  const failed: Switch | undefined =
    switchSave.isError && !confirming && !revisionChanged(switchSave.error) ? switchSave.variables?.kind : undefined;
  const switchFailure = <Failure className="my-0" error={switchSave.error} title="The setting was not saved" />;
  return (
    <>
      {conflicted && (
        <Callout tone="warning" alert className="mb-4" title={`${settingsChanged}.`}>
          The current settings are shown.
        </Callout>
      )}
      <Section
        title="SDK and API"
        description="The CLI, the SDKs and API keys let scripts, CI jobs and your own tools search code and read
      files in this workspace."
      >
        <SettingRows>
          <SwitchSetting
            name="SDK and API access"
            checked={open('api')}
            disabled={switchSave.isPending}
            onRequest={writable ? (next) => request('api', next) : undefined}
            write={write}
            value="Members can use the CLI, the SDKs and API keys."
          >
            {failed === 'api' && switchFailure}
          </SwitchSetting>
          {open('api') && <Who policy={policy} channel="api" writable={writable} />}
          {open('api') && <ClientAgent channel="api" />}
          <PersonalApiKeys writable={writable} />
        </SettingRows>
      </Section>
      <Section
        title="MCP clients"
        description="Coding agents such as Claude Code, Cursor and VS Code connect over MCP, so they can search this
      workspace while they work."
      >
        <SettingRows>
          <SwitchSetting
            name="MCP access"
            checked={open('mcp')}
            disabled={switchSave.isPending}
            onRequest={writable ? (next) => request('mcp', next) : undefined}
            write={write}
            value="Members can connect coding agents."
          >
            {failed === 'mcp' && switchFailure}
          </SwitchSetting>
          {open('mcp') && <Who policy={policy} channel="mcp" writable={writable} />}
          {open('mcp') && <ClientAgent channel="mcp" />}
          {open('mcp') && (
            <DialogSetting
              name="Allowed MCP clients"
              label="Change allowed MCP clients"
              writable={writable}
              value={<AllowedClients policy={policy} />}
              onOpen={() => {
                setConflicted(false);
                setEditor(openEditor(policy));
              }}
              dialog={(close) =>
                editor && (
                  <AllowedClientsDialog
                    policy={policy}
                    editor={editor}
                    onChange={setEditor}
                    onClose={(outcome) => {
                      setEditor(null);
                      close(outcome);
                    }}
                    onConflict={() => {
                      conflict();
                      close();
                    }}
                  />
                )
              }
            />
          )}
        </SettingRows>
      </Section>
      {confirming && (
        <TurnOff
          kind={confirming}
          pending={switchSave.isPending}
          error={switchSave.error ?? undefined}
          onConfirm={() => switchSave.mutate({ kind: confirming, next: channelChange(confirming, 'Off') })}
          onClose={() => {
            setConfirming(null);
            switchSave.reset();
          }}
        />
      )}
    </>
  );
}

function store(scope: SecurityScope, saved: BrowserClientPolicy) {
  scope.queries.setQueryData(settingsKeys.clientPolicy(scope), saved);
  refresh(scope);
}

// Members' view of the policy (Connect, the setup prompt) changes with it.
function refresh(scope: SecurityScope) {
  if (scope.signal.aborted) return;
  void scope.queries.invalidateQueries({ queryKey: settingsKeys.clientPolicy(scope) });
  void scope.queries.invalidateQueries({ queryKey: connectKeys.access(scope) });
}

function TurnOff({
  kind,
  pending,
  error,
  onConfirm,
  onClose,
}: {
  kind: Switch;
  pending: boolean;
  error?: unknown;
  onConfirm: () => void;
  onClose: () => void;
}) {
  const write = useWriteAction('ClientApplicationsWrite');
  const api = kind === 'api';
  return (
    <ConfirmDialog
      write={write}
      title={api ? 'Turn off SDK and API access?' : 'Turn off MCP access?'}
      action="Turn off"
      pendingAction="Turning off…"
      destructive
      description={
        <p>
          {api
            ? 'The CLI, the SDKs and every API key stop working in this workspace until access is turned on again. Keys are kept.'
            : 'Every coding agent signed in to this workspace stops working until MCP access is turned on again.'}
        </p>
      }
      pending={pending}
      error={error}
      errorTitle="The setting was not saved"
      onConfirm={onConfirm}
      onClose={onClose}
    />
  );
}

/** Who may connect on an open channel: every member or the members of selected groups. */
function Who({ policy, channel, writable }: { policy: BrowserClientPolicy; channel: Channel; writable: boolean }) {
  return (
    <DialogSetting
      name="Who can connect"
      label={channel === 'api' ? 'Change who can use SDK and API access' : 'Change who can use MCP access'}
      writable={writable}
      value={whoText(policy, channel)}
      dialog={(close) => <WhoDialog policy={policy} channel={channel} onClose={close} />}
    />
  );
}

/**
 * Change of who may connect on a channel, in a dialog: every member or the members of selected groups. It warns when the change stops
 * other members' connections, and when the caller is in none of the selected groups.
 */
function WhoDialog({ policy, channel, onClose }: { policy: BrowserClientPolicy; channel: Channel; onClose: SettingDialogClose }) {
  const write = useWriteAction('ClientApplicationsWrite');
  const scope = useSecurityScope();
  const id = useId();
  const saved = channelAccess(policy, channel);
  const [access, setAccess] = useState<BrowserChannelAccess>(saved.access);
  const [groups, setGroups] = useState<Choice[]>(
    saved.groups.map((group) => ({ id: group.groupId, name: group.name, kind: 'Group' as const })),
  );
  const directory = useDirectorySource(['Group']);
  const ids = access === 'Groups' ? groups.map((group) => group.id) : [];
  const changed =
    access !== saved.access ||
    [...ids].sort().join() !==
      saved.groups
        .map((group) => group.groupId)
        .sort()
        .join();
  const save = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetClientPolicy({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: policyBody(policy, channelChange(channel, access, ids)),
          }),
        ),
      ),
    onSuccess: (next) => {
      store(scope, next);
      onClose('saved');
    },
  });
  const what = channel === 'api' ? 'CLI, SDK and API key' : 'coding agent';
  return (
    <SettingDialog
      title="Who can connect"
      description={
        channel === 'api'
          ? 'Who can use the CLI, the SDKs and API keys in this workspace.'
          : 'Who can connect coding agents to this workspace.'
      }
      wide
      action="Save changes"
      write={write}
      ready={access !== 'Groups' || ids.length > 0}
      pending={save.isPending}
      error={save.error}
      errorTitle="The setting was not saved"
      onSubmit={() => (changed ? save.mutate() : onClose())}
      onClose={onClose}
    >
      <RadioGroup
        value={access}
        onValueChange={(value) => setAccess(value as BrowserChannelAccess)}
        aria-label="Who can connect"
        className="gap-2"
      >
        <div className="flex items-center gap-2">
          <RadioGroupItem id={`${id}-all`} value="AllMembers" autoFocus={access === 'AllMembers'} />
          <Label htmlFor={`${id}-all`} className="font-normal">
            Every member
          </Label>
        </div>
        <div className="flex items-center gap-2">
          <RadioGroupItem id={`${id}-groups`} value="Groups" autoFocus={access === 'Groups'} />
          <Label htmlFor={`${id}-groups`} className="font-normal">
            Members of selected groups
          </Label>
        </div>
      </RadioGroup>
      {access === 'Groups' && <MultiSelect label="Groups" source={directory} value={groups} onChange={setGroups} />}
      {access === 'Groups' && changed && (
        <Callout tone="warning">After saving, every {what} connection of members outside these groups stops working.</Callout>
      )}
      {access === 'Groups' && ids.length > 0 && excludesCaller(policy, ids) && (
        <Callout tone="warning">You are in none of these groups, so your own {what} connections stop working too.</Callout>
      )}
    </SettingDialog>
  );
}

/** The allowed clients: every client, or the selected clients by name with their marks and every custom client ID. */
function AllowedClients({ policy }: { policy: BrowserClientPolicy }) {
  if (policy.mcpClients === 'All') return <>Every MCP client. Each member approves a client when signing it in.</>;
  const names = selectedCatalogue(policy),
    custom = customClientIds(policy);
  if (names.length + custom.length === 0) return <>None. Members cannot sign in any MCP client.</>;
  return (
    <span className="mt-1 grid gap-2">
      {names.length > 0 && (
        <span className="flex flex-wrap gap-x-4 gap-y-1 text-foreground">
          {names.map((item) => (
            <span key={item.name} className="inline-flex items-center gap-1.5">
              {catalogueMarks[item.name] && <BrandMark mark={catalogueMarks[item.name]} className="size-4" />}
              {item.displayName}
            </span>
          ))}
        </span>
      )}
      {custom.length > 0 && (
        <span className="grid gap-0.5">
          <span>
            {custom.length} custom {custom.length === 1 ? 'client' : 'clients'}
          </span>
          {custom.map((id) => (
            <span key={id} className="break-all font-mono text-code text-foreground">
              {id}
            </span>
          ))}
        </span>
      )}
    </span>
  );
}

/**
 * Change of Allowed MCP clients, in a dialog: every client or a selection of catalogue clients and custom client IDs. Removing a
 * custom client ID marks it until saved; a typed client ID is part of the change, and an invalid one blocks Save with its reason.
 */
function AllowedClientsDialog({
  policy,
  editor,
  onChange,
  onClose,
  onConflict,
}: {
  policy: BrowserClientPolicy;
  editor: ClientsEditor;
  onChange: (editor: ClientsEditor) => void;
  onClose: SettingDialogClose;
  onConflict: () => void;
}) {
  const write = useWriteAction('ClientApplicationsWrite');
  const scope = useSecurityScope();
  const id = useId();
  const [attempted, setAttempted] = useState(false);
  // A change made elsewhere to the policy the editor opened with closes it as a conflict.
  useEffect(() => {
    if (editorConflicted(editor, policy)) onConflict();
  }, [editor, policy, onConflict]);
  const check = checkEditor(policy, editor);
  const { summary, stopping } = editorChange(policy, editor, check.selected);
  const save = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetClientPolicy({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: editorBody(policy, editor, check.selected),
          }),
        ),
      ),
    onSuccess: (next) => {
      store(scope, next);
      onClose('saved');
    },
    onError: (error) => {
      if (revisionChanged(error)) onConflict();
    },
  });
  const set = (change: Partial<ClientsEditor>) => onChange({ ...editor, ...change });
  const submit = () => {
    setAttempted(true);
    if (!check.problem && summary) save.mutate();
    else if (!check.problem) onClose();
  };
  const typedInvalid = check.problem === 'typed';
  const options = policy.catalogue.map((item) => ({
    value: item.name,
    label: item.displayName,
    icon: catalogueMarks[item.name] ? <BrandMark mark={catalogueMarks[item.name]} /> : null,
  }));
  const custom = customClientIds(policy);
  return (
    <SettingDialog
      title="Allowed MCP clients"
      description="The coding agents members can sign in to this workspace."
      wide
      action="Save changes"
      write={write}
      pending={save.isPending}
      error={save.error}
      errorTitle="The setting was not saved"
      onSubmit={submit}
      onClose={onClose}
      summary={
        <p aria-live="polite" className="mr-auto text-muted-foreground">
          {summary ?? 'No changes yet'}
        </p>
      }
    >
      <RadioGroup
        value={editor.mode}
        onValueChange={(value) => set({ mode: value as ClientsEditor['mode'] })}
        aria-label="Allowed MCP clients"
        className="flex flex-wrap gap-x-6 gap-y-2"
      >
        <div className="flex items-center gap-2">
          <RadioGroupItem id={`${id}-all`} value="All" autoFocus={editor.mode === 'All'} />
          <Label htmlFor={`${id}-all`} className="font-normal">
            Every MCP client
          </Label>
        </div>
        <div className="flex items-center gap-2">
          <RadioGroupItem id={`${id}-selected`} value="Selected" autoFocus={editor.mode === 'Selected'} />
          <Label htmlFor={`${id}-selected`} className="font-normal">
            Only selected clients
          </Label>
        </div>
      </RadioGroup>
      {editor.mode === 'Selected' && (
        <>
          <CheckboxTiles
            label="Clients"
            options={options}
            value={editor.names}
            onValueChange={(names) => set({ names })}
            saved={policy.mcpClients === 'Selected' ? selectedCatalogue(policy).map((item) => item.name) : []}
          />
          {custom.length > 0 && (
            <div className="grid gap-2">
              <h3 className="font-medium">
                Other clients<span className="font-normal text-muted-foreground tabular"> · {custom.length}</span>
              </h3>
              <ul className="surface-group divide-y divide-hairline">
                {custom.map((client) => {
                  const removed = editor.removed.includes(client);
                  return (
                    <li key={client} className={cn('flex items-center gap-3 py-2 pr-2 pl-4', removed && 'bg-warning-container/50')}>
                      <span className="grid min-w-0 flex-1">
                        <span className={cn('break-all font-mono text-code', removed && 'text-muted-foreground line-through')}>
                          {client}
                        </span>
                        {removed && <span className="text-xs text-warning">Will be removed</span>}
                      </span>
                      {removed ? (
                        <Button
                          type="button"
                          variant="ghost"
                          size="sm"
                          aria-label={`Undo removing ${client}`}
                          onClick={() => set({ removed: editor.removed.filter((item) => item !== client) })}
                        >
                          Undo
                        </Button>
                      ) : (
                        <Button
                          type="button"
                          variant="ghost"
                          size="icon-sm"
                          aria-label={`Remove ${client}`}
                          onClick={() => set({ removed: [...editor.removed, client] })}
                        >
                          <XIcon />
                        </Button>
                      )}
                    </li>
                  );
                })}
              </ul>
            </div>
          )}
          <div className="grid gap-1.5">
            <Label htmlFor={`${id}-typed`}>Add a client ID</Label>
            <Input
              id={`${id}-typed`}
              value={editor.typed}
              onChange={(event) => set({ typed: event.target.value })}
              spellCheck={false}
              autoComplete="off"
              placeholder="https://example.com/client.json"
              className="font-mono text-code"
              aria-invalid={typedInvalid && attempted}
              aria-describedby={typedInvalid && attempted ? `${id}-typed-error` : `${id}-typed-hint`}
            />
            {typedInvalid && attempted ? (
              <p id={`${id}-typed-error`} role="alert" className="text-danger">
                Not saved: use an https address without a query, such as https://example.com/client.json, or clear the field.
              </p>
            ) : (
              <p id={`${id}-typed-hint`} className="text-muted-foreground">
                The https address of the client’s metadata document. It is added when you save.
              </p>
            )}
          </div>
          {check.problem === 'tooMany' && (
            <p role="alert" className="text-danger">
              Select at most {maximumSelectedClients} clients.
            </p>
          )}
        </>
      )}
      {stopping && (
        <Callout tone="warning">
          After saving,{' '}
          <strong className="font-semibold">
            {stopping.clients} {stopping.one ? 'stops' : 'stop'} working
          </strong>{' '}
          for every member who signed {stopping.one ? 'it' : 'them'} in.
        </Callout>
      )}
    </SettingDialog>
  );
}

/** Reloads the workspace's key policy and the caller's own, which follows it. */
function refreshKeyPolicy(scope: SecurityScope) {
  if (scope.signal.aborted) return;
  void scope.queries.invalidateQueries({ queryKey: apiKeyPolicyQuery(scope).queryKey });
  void scope.queries.invalidateQueries({ queryKey: connectKeys.policy(scope) });
}

const days = (value: number) => `${value} ${value === 1 ? 'day' : 'days'}`;

/**
 * Whether people may create their own API keys (a select that saves the change), and the longest lifetime of a personal key and of a
 * service account key (Change opens a dialog). Both save the whole key policy with its revision. A member's own setting on their page
 * overrides whether they may create keys. An empty lifetime uses the installation's.
 */
function PersonalApiKeys({ writable }: { writable: boolean }) {
  const query = useQuery(apiKeyPolicyQuery(useSecurityScope()));
  const policy = query.data;
  if (query.isError || !policy) {
    const value = query.isError ? 'Not available' : 'Loading…';
    return (
      <>
        <SettingRow name="Personal API keys" value={value} />
        <SettingRow name="Key lifetimes" value={value} />
      </>
    );
  }
  return (
    <>
      <PersonalApiKeysSetting policy={policy} />
      <DialogSetting
        name="Key lifetimes"
        label="Change key lifetimes"
        writable={writable}
        value={
          <>
            Personal keys up to {days(timeSpanDays(policy.personalMaximumLifetime))}
            {policy.personalMaxLifetimeDays == null && ' (installation default)'} · service account keys
            {policy.serviceMaximumLifetime ? ` up to ${days(timeSpanDays(policy.serviceMaximumLifetime))}` : ' without a limit'}
            {policy.serviceMaxLifetimeDays == null && ' (installation default)'}
          </>
        }
        dialog={(close) => <KeyLifetimesDialog policy={policy} onClose={close} />}
      />
    </>
  );
}

function PersonalApiKeysSetting({ policy }: { policy: BrowserApiKeyPolicy }) {
  const write = useWriteAction('ClientApplicationsWrite');
  const scope = useSecurityScope();
  const save = useMutation({
    mutationFn: (setting: BrowserTenantApiKeySetting) =>
      scope.run((signal) =>
        responseData(
          browserSetTenantApiKeyPolicy({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: {
              personalApiKeys: setting,
              personalMaxLifetimeDays: policy.personalMaxLifetimeDays,
              serviceMaxLifetimeDays: policy.serviceMaxLifetimeDays,
              expectedRevision: policy.revision,
            },
          }),
        ),
      ),
    onSuccess: () => refreshKeyPolicy(scope),
  });
  const options: { value: BrowserTenantApiKeySetting; label: string }[] = [
    { value: 'Inherit', label: `Default (${policy.installationDefaults.enabled ? 'on' : 'off'})` },
    { value: 'Enabled', label: 'On' },
    { value: 'Disabled', label: 'Off' },
  ];
  return (
    <SelectSetting
      name="Personal API keys"
      value={policy.personalApiKeys}
      options={options}
      write={write}
      save={save}
      description="People can create their own API keys. Default follows the installation. A member’s own setting overrides this."
    />
  );
}

function KeyLifetimesDialog({ policy, onClose }: { policy: BrowserApiKeyPolicy; onClose: SettingDialogClose }) {
  const write = useWriteAction('ClientApplicationsWrite');
  const scope = useSecurityScope();
  const id = useId();
  const [personal, setPersonal] = useState(policy.personalMaxLifetimeDays == null ? '' : String(policy.personalMaxLifetimeDays));
  const [service, setService] = useState(policy.serviceMaxLifetimeDays == null ? '' : String(policy.serviceMaxLifetimeDays));
  const parse = (text: string) =>
    text.trim() === '' ? null : /^\d{1,4}$/.test(text.trim()) && Number(text) >= 1 && Number(text) <= 3650 ? Number(text) : undefined;
  const lifetimes = { personal: parse(personal), service: parse(service) };
  const invalid = 'Enter 1 to 3650 days, or leave it empty for the installation default.';
  const save = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetTenantApiKeyPolicy({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: {
              personalApiKeys: policy.personalApiKeys,
              personalMaxLifetimeDays: lifetimes.personal,
              serviceMaxLifetimeDays: lifetimes.service,
              expectedRevision: policy.revision,
            },
          }),
        ),
      ),
    onSuccess: () => {
      refreshKeyPolicy(scope);
      onClose('saved');
    },
  });
  return (
    <SettingDialog
      title="Key lifetimes"
      description="How long a key stays valid at most, counted from its creation. A shorter limit also ends older keys."
      action="Save"
      write={write}
      ready={lifetimes.personal !== undefined && lifetimes.service !== undefined}
      pending={save.isPending}
      error={save.error}
      errorTitle="The setting was not saved"
      onSubmit={() => save.mutate()}
      onClose={onClose}
    >
      <Field
        id={`${id}-personal`}
        label="Personal keys (days)"
        error={lifetimes.personal === undefined ? invalid : undefined}
        hint={`Empty uses the installation default, ${days(timeSpanDays(policy.installationDefaults.maximumLifetime))}.`}
      >
        <Input
          id={`${id}-personal`}
          inputMode="numeric"
          value={personal}
          onChange={(event) => setPersonal(event.target.value)}
          className="w-32 tabular"
          aria-describedby={`${id}-personal-hint`}
          autoComplete="off"
          autoFocus
        />
      </Field>
      <Field
        id={`${id}-service`}
        label="Service account keys (days)"
        error={lifetimes.service === undefined ? invalid : undefined}
        hint="Empty uses the installation default."
      >
        <Input
          id={`${id}-service`}
          inputMode="numeric"
          value={service}
          onChange={(event) => setService(event.target.value)}
          className="w-32 tabular"
          aria-describedby={`${id}-service-hint`}
          autoComplete="off"
        />
      </Field>
    </SettingDialog>
  );
}
