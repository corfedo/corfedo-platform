import type { BrowserChannelAccess, BrowserClientPolicy, BrowserClientPolicySet, BrowserMcpClientSelection } from '../../api/generated';
import type { MarkName } from '../../components/corfedo/brand/marks';

/** The brand mark of each catalogue client. */
export const catalogueMarks: Record<string, MarkName> = {
  'claude-code': 'claude-code',
  cursor: 'cursor',
  vscode: 'vscode',
  codex: 'codex',
  antigravity: 'antigravity',
  'copilot-cli': 'copilot-cli',
  kiro: 'kiro',
  claude: 'claude',
  goose: 'goose',
};

export type Channel = 'api' | 'mcp';

/** A channel's access and groups as the policy holds them. */
export function channelAccess(policy: BrowserClientPolicy, channel: Channel) {
  return channel === 'api'
    ? { access: policy.apiAccess, groups: policy.apiGroups }
    : { access: policy.mcpAccess, groups: policy.mcpGroups };
}

/** The request that saves `policy` as it is, with `change` applied: a channel's access and groups, or the MCP client selection. */
export function policyBody(policy: BrowserClientPolicy, change: Partial<BrowserClientPolicySet> = {}): BrowserClientPolicySet {
  return {
    apiAccess: policy.apiAccess,
    apiGroups: policy.apiGroups.map((group) => group.groupId),
    mcpAccess: policy.mcpAccess,
    mcpGroups: policy.mcpGroups.map((group) => group.groupId),
    mcpClients: policy.mcpClients,
    selectedMcpClients: policy.selectedMcpClients,
    expectedRevision: policy.revision,
    ...change,
  };
}

/** The change that sets a channel's access; only Groups keeps groups. */
export function channelChange(channel: Channel, access: BrowserChannelAccess, groups: string[] = []): Partial<BrowserClientPolicySet> {
  const kept = access === 'Groups' ? groups : [];
  return channel === 'api' ? { apiAccess: access, apiGroups: kept } : { mcpAccess: access, mcpGroups: kept };
}

/** Who may connect on an open channel, as the setting row says it. */
export function whoText(policy: BrowserClientPolicy, channel: Channel) {
  const { access, groups } = channelAccess(policy, channel);
  if (access !== 'Groups') return 'Every member';
  return groups.length ? `Members of ${listed(groups.map((group) => group.name))}` : 'Nobody. The selected groups were deleted.';
}

/** Whether saving Groups with `groups` leaves the caller outside every group, so their own connections on the channel stop. */
export const excludesCaller = (policy: BrowserClientPolicy, groups: string[]) =>
  !groups.some((group) => policy.callerGroups.includes(group));

/** Selected entries that are not catalogue names: custom client ID URLs. */
export function customClientIds(policy: BrowserClientPolicy) {
  const names = new Set(policy.catalogue.map((item) => item.name));
  return policy.selectedMcpClients.filter((entry) => !names.has(entry));
}

/** The selected catalogue clients in catalogue order. */
export function selectedCatalogue(policy: BrowserClientPolicy) {
  return policy.catalogue.filter((item) => policy.selectedMcpClients.includes(item.name));
}

/** The allowed MCP clients as a sentence: every client, or the selected catalogue clients and the number of custom client IDs. */
export function allowedClientsText(policy: BrowserClientPolicy) {
  if (policy.mcpClients === 'All') return 'Every MCP client. Each member approves a client when signing it in.';
  const custom = customClientIds(policy).length;
  const parts = [...selectedCatalogue(policy).map((item) => item.displayName), ...(custom ? [customCount(custom)] : [])];
  return parts.length ? `Only ${parts.join(', ')}` : 'None. Members cannot sign in any MCP client.';
}

/** A policy selects at most this many clients, catalogue names and custom client IDs together. */
export const maximumSelectedClients = 100;

/**
 * A client ID as the server accepts it: an https URL of at most 512 characters in canonical form (lower-case host, no default
 * port, no dot segments), without credentials, query or fragment, and with a path other than `/`.
 */
export function isClientId(value: string) {
  if (value.length > 512 || !value.startsWith('https://')) return false;
  try {
    const url = new URL(value);
    return url.href === value && !url.username && !url.password && !url.search && !url.hash && url.pathname !== '/';
  } catch {
    return false;
  }
}

/**
 * The allowed-clients editor: the choice between every client and a selection, the selected catalogue clients, the saved custom client
 * IDs with those marked for removal, the client ID typed into the add field, and the policy revision the editor saves against.
 */
export type ClientsEditor = { mode: BrowserMcpClientSelection; names: string[]; removed: string[]; typed: string; revision: string };

export function openEditor(policy: BrowserClientPolicy): ClientsEditor {
  return {
    mode: policy.mcpClients,
    names: selectedCatalogue(policy).map((item) => item.name),
    removed: [],
    typed: '',
    revision: policy.revision,
  };
}

/**
 * The revision the editor saves against after a switch on the same page saved `saved` over `previous`. A switch save changes only the
 * switch fields, so an editor holding `previous` moves to `saved`; any other revision change stays a conflict.
 */
export function followSwitchSave(editor: ClientsEditor, previous: string, saved: string): ClientsEditor {
  return editor.revision === previous ? { ...editor, revision: saved } : editor;
}

/** Whether the policy changed since the editor opened, other than by a switch saved on the same page. */
export const editorConflicted = (editor: ClientsEditor, policy: BrowserClientPolicy) => editor.revision !== policy.revision;

/** `selected` leaves out a typed client ID while it is invalid. */
export type EditorCheck = { selected: string[]; problem?: 'typed' | 'tooMany' };

/**
 * The selection the editor saves, catalogue clients first, then kept and typed custom client IDs, and what blocks Save: a typed client ID
 * the server would refuse (it is part of the change, so it is never dropped silently) or more clients than a policy holds.
 */
export function checkEditor(policy: BrowserClientPolicy, editor: ClientsEditor): EditorCheck {
  if (editor.mode === 'All') return { selected: [] };
  const typed = editor.typed.trim();
  const custom = customClientIds(policy).filter((id) => !editor.removed.includes(id));
  const valid = !typed || isClientId(typed);
  const selected = [
    ...policy.catalogue.map((item) => item.name).filter((name) => editor.names.includes(name)),
    ...custom,
    ...(typed && valid && !custom.includes(typed) ? [typed] : []),
  ];
  return { selected, problem: !valid ? 'typed' : selected.length > maximumSelectedClients ? 'tooMany' : undefined };
}

/** The request that saves the editor: the latest saved switch values with the editor's selection, against the editor's revision. */
export function editorBody(policy: BrowserClientPolicy, editor: ClientsEditor, selected: string[]): BrowserClientPolicySet {
  return policyBody(policy, {
    mcpClients: editor.mode,
    selectedMcpClients: editor.mode === 'All' ? [] : selected,
    expectedRevision: editor.revision,
  });
}

const customCount = (count: number) => `${count} custom ${count === 1 ? 'client' : 'clients'}`;
const listed = (parts: string[]) => (parts.length <= 1 ? parts.join('') : `${parts.slice(0, -1).join(', ')} and ${parts.at(-1)}`);

export type EditorChange = { summary?: string; stopping?: { clients: string; one: boolean } };

/**
 * What saving the editor changes, as the summary beside Save ("Adds Visual Studio Code · removes Cursor and 1 custom client") and the
 * clients that stop working ("Cursor and 1 custom client"; "Every MCP client not selected"). Nothing is returned for an unchanged editor.
 */
export function editorChange(policy: BrowserClientPolicy, editor: ClientsEditor, selected: string[]): EditorChange {
  const names = new Map(policy.catalogue.map((item) => [item.name, item.displayName]));
  const describe = (entries: string[]) => {
    const custom = entries.filter((entry) => !names.has(entry)).length;
    return listed([
      ...entries.filter((entry) => names.has(entry)).map((entry) => names.get(entry)!),
      ...(custom ? [customCount(custom)] : []),
    ]);
  };
  if (editor.mode === 'All') return policy.mcpClients === 'All' ? {} : { summary: 'Allows every MCP client' };
  if (policy.mcpClients === 'All')
    return {
      summary: selected.length ? `Allows only ${describe(selected)}` : 'Allows no MCP client',
      stopping: { clients: selected.length ? 'Every MCP client not selected' : 'Every MCP client', one: true },
    };
  const added = selected.filter((entry) => !policy.selectedMcpClients.includes(entry));
  const removed = policy.selectedMcpClients.filter((entry) => !selected.includes(entry));
  const summary = [
    added.length && `Adds ${describe(added)}`,
    removed.length && `${added.length ? 'removes' : 'Removes'} ${describe(removed)}`,
  ]
    .filter(Boolean)
    .join(' · ');
  return {
    summary: summary || undefined,
    stopping: removed.length ? { clients: describe(removed), one: removed.length === 1 } : undefined,
  };
}
