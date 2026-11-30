import { describe, expect, it } from 'vitest';
import type { BrowserClientPolicy } from '../../api/generated';
import {
  allowedClientsText,
  channelChange,
  checkEditor,
  customClientIds,
  editorBody,
  editorChange,
  editorConflicted,
  excludesCaller,
  followSwitchSave,
  isClientId,
  openEditor,
  policyBody,
  whoText,
} from './clientAccess';

const policy = (extra: Partial<BrowserClientPolicy>): BrowserClientPolicy => ({
  apiAccess: 'AllMembers',
  apiGroups: [],
  mcpAccess: 'AllMembers',
  mcpGroups: [],
  callerGroups: [],
  mcpClients: 'All',
  selectedMcpClients: [],
  revision: '1',
  catalogue: [
    { name: 'claude-code', displayName: 'Claude Code', clientIds: [] },
    { name: 'cursor', displayName: 'Cursor', clientIds: [] },
    { name: 'vscode', displayName: 'Visual Studio Code', clientIds: [] },
  ],
  ...extra,
});
const custom = 'https://tools.example.test/client.json',
  other = 'https://agents.example.test/oauth/client.json';
const selected = policy({ mcpClients: 'Selected', selectedMcpClients: ['cursor', custom, 'claude-code', other] });

describe('client access', () => {
  it('names the allowed MCP clients and counts custom client IDs', () => {
    expect(allowedClientsText(policy({}))).toBe('Every MCP client. Each member approves a client when signing it in.');
    expect(allowedClientsText(selected)).toBe('Only Claude Code, Cursor, 2 custom clients');
    expect(customClientIds(selected)).toEqual([custom, other]);
    expect(allowedClientsText(policy({ mcpClients: 'Selected' }))).toBe('None. Members cannot sign in any MCP client.');
  });

  it('accepts only canonical client ID URLs, as the server does', () => {
    for (const value of [
      'https://c.test/',
      'https://C.test/c.json',
      'https://c.test:443/c.json',
      'https://c.test/a/../c.json',
      'https://c.test/c.json?x=1',
      'https://c.test/c.json#x',
      'https://u@c.test/c.json',
      `https://c.test/${'a'.repeat(500)}`,
    ])
      expect(isClientId(value), value).toBe(false);
    expect(isClientId('https://c.test:8443/oauth/client.json')).toBe(true);
  });
});

describe('allowed clients editor', () => {
  it('keeps the opening revision, follows a switch saved over it and treats any other change as a conflict', () => {
    const editor = openEditor(selected);
    expect(editor.revision).toBe('1');
    const moved = followSwitchSave(editor, '1', '2');
    expect(moved.revision).toBe('2');
    expect(editorConflicted(moved, { ...selected, revision: '2' })).toBe(false);
    // A switch saved over a revision the editor never held does not move it.
    expect(followSwitchSave(editor, '5', '6').revision).toBe('1');
    expect(editorConflicted(editor, { ...selected, revision: '2' })).toBe(true);
  });

  it('saves the latest switch values with the selection, against the editor revision', () => {
    const editor = followSwitchSave({ ...openEditor(selected), names: ['claude-code'] }, '1', '2');
    const latest = { ...selected, apiAccess: 'Groups' as const, apiGroups: [{ groupId: 'g1', name: 'Platform' }], revision: '2' };
    const { selected: entries } = checkEditor(latest, editor);
    expect(editorBody(latest, editor, entries)).toEqual({
      apiAccess: 'Groups',
      apiGroups: ['g1'],
      mcpAccess: 'AllMembers',
      mcpGroups: [],
      mcpClients: 'Selected',
      selectedMcpClients: ['claude-code', custom, other],
      expectedRevision: '2',
    });
    expect(editorBody(latest, { ...editor, mode: 'All' }, entries).selectedMcpClients).toEqual([]);
  });

  it('makes a typed client ID part of the change and blocks Save while it is invalid', () => {
    const editor = { ...openEditor(selected), removed: [other] };
    expect(checkEditor(selected, { ...editor, typed: ' https://new.example.test/c.json ' }).selected).toEqual([
      'claude-code',
      'cursor',
      custom,
      'https://new.example.test/c.json',
    ]);
    expect(checkEditor(selected, { ...editor, typed: 'http://localhost:3000/client.json' })).toEqual({
      selected: ['claude-code', 'cursor', custom],
      problem: 'typed',
    });
    expect(checkEditor(selected, { ...editor, typed: custom }).selected).toEqual(['claude-code', 'cursor', custom]);
    const many = Array.from({ length: 101 }, (_, index) => `https://c${index}.test/c.json`);
    expect(
      checkEditor(
        policy({ mcpClients: 'Selected', selectedMcpClients: many }),
        openEditor(policy({ mcpClients: 'Selected', selectedMcpClients: many })),
      ).problem,
    ).toBe('tooMany');
  });

  it('summarises the change and names the clients that stop working', () => {
    const editor = { ...openEditor(selected), names: ['claude-code', 'vscode'], removed: [other] };
    const { selected: entries } = checkEditor(selected, editor);
    expect(editorChange(selected, editor, entries)).toEqual({
      summary: 'Adds Visual Studio Code · removes Cursor and 1 custom client',
      stopping: { clients: 'Cursor and 1 custom client', one: false },
    });
    expect(editorChange(selected, openEditor(selected), checkEditor(selected, openEditor(selected)).selected)).toEqual({
      summary: undefined,
      stopping: undefined,
    });
    const typed = { ...openEditor(selected), typed: 'https://new.example.test/c.json' };
    expect(editorChange(selected, typed, checkEditor(selected, typed).selected)).toEqual({
      summary: 'Adds 1 custom client',
      stopping: undefined,
    });
    expect(editorChange(selected, { ...editor, mode: 'All' }, [])).toEqual({ summary: 'Allows every MCP client' });
    const all = policy({});
    expect(editorChange(all, { ...openEditor(all), mode: 'Selected', names: ['cursor'] }, ['cursor'])).toEqual({
      summary: 'Allows only Cursor',
      stopping: { clients: 'Every MCP client not selected', one: true },
    });
  });

  it('sets who can connect per channel and warns when the caller is outside the groups', () => {
    const groups = policy({
      mcpAccess: 'Groups',
      mcpGroups: [
        { groupId: 'g1', name: 'Platform' },
        { groupId: 'g2', name: 'Security' },
      ],
      callerGroups: ['g2'],
    });
    expect(whoText(groups, 'api')).toBe('Every member');
    expect(whoText(groups, 'mcp')).toBe('Members of Platform and Security');
    expect(whoText({ ...groups, mcpGroups: [] }, 'mcp')).toBe('Nobody. The selected groups were deleted.');
    expect(policyBody(groups, channelChange('api', 'Off', ['g1']))).toMatchObject({
      apiAccess: 'Off',
      apiGroups: [],
      mcpAccess: 'Groups',
      mcpGroups: ['g1', 'g2'],
    });
    expect(policyBody(groups, channelChange('mcp', 'AllMembers', ['g1']))).toMatchObject({ mcpAccess: 'AllMembers', mcpGroups: [] });
    expect([excludesCaller(groups, ['g1']), excludesCaller(groups, ['g1', 'g2'])]).toEqual([true, false]);
  });
});
