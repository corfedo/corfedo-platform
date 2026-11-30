import { useId, useState, type ReactNode } from 'react';
import { Link } from '@tanstack/react-router';
import { useMutation, useQuery } from '@tanstack/react-query';
import { browserSetAiClientAgents, type BrowserAiClientAgent, type BrowserAiClientAgents } from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import type { SecurityScope } from '../../app/security';
import { Failure } from '../../components/Primitives';
import { useReturnFocus } from '../../components/corfedo/dialogs';
import { SelectSetting, SettingDialog, SettingRow, SwitchSetting } from '../../components/corfedo/SettingRows';
import { tenantQuery } from '../access/queries';
import { managedProfilesQuery, aiSettingsKeys } from '../aiSettings/queries';
import { clientAgentsQuery, clientAgentStatusQuery, settingsKeys } from './queries';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { Label } from '@/components/ui/label';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';

export type AgentChannel = 'api' | 'mcp';

const names: Record<AgentChannel, string> = { api: 'SDK and API access', mcp: 'MCP access' };
// Who the agent answers on each channel, for the profile row.
const askers: Record<AgentChannel, string> = { api: 'the CLI, the SDKs and API keys', mcp: 'coding agents' };
// What the switch controls; the switch shows whether it is on.
const descriptions: Record<AgentChannel, string> = {
  api: 'The CLI, the SDKs and API keys can use Corfedo AI.',
  mcp: 'Coding agents can ask Corfedo AI.',
};

/**
 * Corfedo AI over one client channel, below that channel's switch: on or off, and the profile its runs use while on. AI
 * administrators change it; other readers see whether it is on.
 */
export function ClientAgent({ channel }: { channel: AgentChannel }) {
  const scope = useSecurityScope();
  const manages = useQuery(tenantQuery(scope)).data?.permissions.includes('AiManage') ?? false;
  return manages ? <ManagedClientAgent channel={channel} /> : <ClientAgentStatus channel={channel} />;
}

function ClientAgentStatus({ channel }: { channel: AgentChannel }) {
  const scope = useSecurityScope();
  const status = useQuery(clientAgentStatusQuery(scope));
  const on = status.data?.[channel] ?? false;
  return (
    <SwitchSetting
      name="Corfedo AI"
      label={`Corfedo AI for ${names[channel]}`}
      checked={on}
      value={status.isError ? 'Not available' : !status.data ? 'Loading…' : descriptions[channel]}
    />
  );
}

function ManagedClientAgent({ channel }: { channel: AgentChannel }) {
  const write = useWriteAction('AiManage');
  const scope = useSecurityScope();
  const agents = useQuery(clientAgentsQuery(scope));
  const profiles = useQuery(managedProfilesQuery(scope));
  const [choosing, setChoosing] = useState(false);
  const save = useMutation({
    mutationFn: ({ current, next }: { current: BrowserAiClientAgents; next: BrowserAiClientAgent }) =>
      saveAgent(scope, current, channel, next),
    onSuccess: () => setChoosing(false),
  });
  const label = `Corfedo AI for ${names[channel]}`;
  if (agents.isError) return <SettingRow name="Corfedo AI" value="Not available" />;
  if (!agents.data) return <SettingRow name="Corfedo AI" value="Loading…" />;
  const current = agents.data,
    agent = current[channel];
  const available = profiles.data?.profiles ?? [];
  const profileName = available.find((item) => item.profileId === agent.profileId)?.name;
  const change = (next: BrowserAiClientAgent) => save.mutate({ current, next });
  const request = (next: boolean) => {
    save.reset();
    if (!next) change({ enabled: false, profileId: agent.profileId });
    else if (agent.profileId && profileName) change({ enabled: true, profileId: agent.profileId });
    else setChoosing(true);
  };
  return (
    <>
      <SwitchSetting
        name="Corfedo AI"
        label={label}
        checked={agent.enabled}
        disabled={save.isPending || choosing}
        onRequest={request}
        write={write}
        value={descriptions[channel]}
      >
        {!choosing && save.isError && <Failure className="my-0" error={save.error} title="The setting was not saved" />}
      </SwitchSetting>
      {choosing && (
        <TurnOn
          profiles={available}
          pending={save.isPending}
          error={save.error ?? undefined}
          onSave={(profileId) => change({ enabled: true, profileId })}
          onCancel={() => {
            setChoosing(false);
            save.reset();
          }}
        />
      )}
      {agent.enabled && (
        <AgentProfile
          channel={channel}
          current={current}
          label={`Profile for ${label}`}
          profiles={available}
          description={
            <>
              The model, tools and limits Corfedo AI uses when {askers[channel]} use it.
              {profiles.isError && ' The profiles are not available.'}
              {profiles.data && !profileName && ' The current profile is not available.'}
            </>
          }
          disabled={save.isPending || !profiles.data}
        />
      )}
    </>
  );
}

/** The profile Corfedo AI uses on a channel while it is on; a choice saves it. */
function AgentProfile({
  channel,
  current,
  label,
  profiles,
  description,
  disabled,
}: {
  channel: AgentChannel;
  current: BrowserAiClientAgents;
  label: string;
  profiles: { profileId: string; name: string }[];
  description: ReactNode;
  disabled: boolean;
}) {
  const write = useWriteAction('AiManage');
  const scope = useSecurityScope();
  const save = useMutation({
    mutationFn: (profileId: string) => saveAgent(scope, current, channel, { enabled: true, profileId }),
  });
  return (
    <SelectSetting
      name="Agent profile"
      label={label}
      description={description}
      value={current[channel].profileId ?? ''}
      write={write}
      save={save}
      options={profiles.map((item) => ({ value: item.profileId, label: item.name }))}
      disabled={disabled}
    />
  );
}

/** Saves one channel's agent with the revision the settings were read at, then stores the saved settings. */
async function saveAgent(scope: SecurityScope, current: BrowserAiClientAgents, channel: AgentChannel, next: BrowserAiClientAgent) {
  const result = await scope.run((signal) =>
    responseData(
      browserSetAiClientAgents({
        client: scope.client,
        signal,
        headers: scope.headers,
        body: { api: current.api, mcp: current.mcp, [channel]: next, expectedRevision: current.revision },
      }),
    ),
  );
  scope.assertCurrent();
  scope.queries.setQueryData(settingsKeys.clientAgents(scope), result);
  refreshAgents(scope);
  return result;
}

/** Turning the agent on asks in a dialog for the profile its runs use when the channel has none yet. */
function TurnOn({
  profiles,
  pending,
  error,
  onSave,
  onCancel,
}: {
  profiles: { profileId: string; name: string; isDefault: boolean }[];
  pending: boolean;
  error?: unknown;
  onSave: (profileId: string) => void;
  onCancel: () => void;
}) {
  const write = useWriteAction('AiManage');
  const id = useId();
  const [profileId, setProfileId] = useState(() => (profiles.find((item) => item.isDefault) ?? profiles[0])?.profileId ?? '');
  if (!profiles.length) return <NoProfile onClose={onCancel} />;
  return (
    <SettingDialog
      title="Turn on Corfedo AI"
      description="Choose the agent profile. Every answer on this channel uses it."
      action="Turn on"
      pendingAction="Turning on…"
      write={write}
      ready={!!profileId}
      pending={pending}
      error={error}
      errorTitle="The setting was not saved"
      onSubmit={() => onSave(profileId)}
      onClose={onCancel}
    >
      <div className="grid gap-1.5">
        <Label htmlFor={`${id}-profile`}>Agent profile</Label>
        <NativeSelect
          id={`${id}-profile`}
          value={profileId}
          onChange={(event) => setProfileId(event.target.value)}
          className="w-60"
          autoFocus
        >
          {profiles.map((item) => (
            <NativeSelectOption key={item.profileId} value={item.profileId}>
              {item.name}
            </NativeSelectOption>
          ))}
        </NativeSelect>
      </div>
    </SettingDialog>
  );
}

/** Turning the agent on without any agent profile says to create one first. */
function NoProfile({ onClose }: { onClose: () => void }) {
  useReturnFocus();
  return (
    <Dialog
      open
      onOpenChange={(open) => {
        if (!open) onClose();
      }}
    >
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Turn on Corfedo AI</DialogTitle>
          <DialogDescription>
            Corfedo AI needs an agent profile.{' '}
            <Link to="/settings/ai/profiles" className="font-medium link">
              Create a profile
            </Link>{' '}
            first.
          </DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" onClick={onClose}>
            Close
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

// The AI settings share one revision, and members' key forms follow whether the API channel is on.
function refreshAgents(scope: SecurityScope) {
  if (scope.signal.aborted) return;
  void scope.queries.invalidateQueries({ queryKey: settingsKeys.clientAgents(scope) });
  void scope.queries.invalidateQueries({ queryKey: aiSettingsKeys.all(scope) });
}
