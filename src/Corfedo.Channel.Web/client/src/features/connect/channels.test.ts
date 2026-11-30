import { describe, expect, it } from 'vitest';
import { oneOf } from '../../routes/search';
import { admittedClients, mcpClients, mcpConfigurations, resolveMcpClient } from './channels';

describe('MCP client selection', () => {
  const values = mcpClients.map((client) => client.value);

  it('prefers the URL, then the local choice, then the first admitted client', () => {
    expect(resolveMcpClient(mcpClients, 'codex', 'cursor')).toBe('codex');
    expect(resolveMcpClient(mcpClients, undefined, 'cursor')).toBe('cursor');
    expect(resolveMcpClient(mcpClients, undefined, 'unknown')).toBe('claude-code');
    expect(resolveMcpClient(mcpClients, undefined, null)).toBe('claude-code');
    const admitted = mcpClients.filter((client) => client.value === 'cursor' || client.value === 'codex');
    expect(resolveMcpClient(admitted, 'claude-code', 'codex')).toBe('codex');
    expect(resolveMcpClient(admitted, 'vscode', null)).toBe('cursor');
    expect(resolveMcpClient([], 'cursor', 'cursor')).toBeUndefined();
  });

  it('admits every client, none while MCP is off, or the selected catalogue clients and Other MCP client for custom client IDs', () => {
    const access: Parameters<typeof admittedClients>[0] = {
      mcpEnabled: true,
      mcpClients: 'Selected',
      selectedCatalogueClients: ['claude-code', 'antigravity'],
      customClientsSelected: false,
    };
    const values = (value: typeof access) => admittedClients(value).map((client) => client.value);
    expect(values({ ...access, mcpClients: 'All' })).toEqual(mcpClients.map((client) => client.value));
    expect(values({ ...access, mcpClients: 'All', mcpEnabled: false })).toEqual([]);
    expect(values(access)).toEqual(['claude-code', 'antigravity']);
    expect(values({ ...access, customClientsSelected: true })).toEqual(['claude-code', 'antigravity', 'generic']);
  });

  it('accepts only known clients from the search parameter', () => {
    expect(oneOf(values, 'vscode')).toBe('vscode');
    expect(oneOf(values, 'VSCode')).toBeUndefined();
    expect(oneOf(values, ['cursor'])).toBeUndefined();
  });

  it('gives every client a tile line naming where its configuration goes', () => {
    expect(mcpClients.map((client) => client.line)).toEqual([
      'One terminal command',
      'Custom connector',
      '.cursor/mcp.json',
      '.vscode/mcp.json',
      '~/.codex/config.toml',
      '.agents/mcp_config.json',
      'One terminal command',
      '.kiro/settings/mcp.json',
      'config.yaml',
      'Streamable HTTP',
    ]);
  });

  it('puts the MCP URL into every configuration', () => {
    for (const client of values)
      for (const setup of mcpConfigurations(client, 'https://corfedo.test/mcp')) expect(setup.code).toContain('https://corfedo.test/mcp');
  });

  it('switches between an app and its CLI where their steps differ', () => {
    expect(Object.fromEntries(values.map((client) => [client, mcpConfigurations(client, url).map((setup) => setup.label)]))).toMatchObject({
      claude: ['Your account', 'Your organization'],
      cursor: ['Cursor', 'Cursor CLI'],
      kiro: ['Kiro', 'Kiro CLI'],
      vscode: ['VS Code'],
    });
    expect(mcpConfigurations('cursor', url)[1].signInCommand).toBe('cursor-agent mcp login corfedo');
  });
});

const url = 'https://acme.corfedo.test/mcp';
const install = (client: Parameters<typeof mcpConfigurations>[0], index = 0) =>
  new URL(mcpConfigurations(client, url)[index].install!.href);

describe('MCP install links', () => {
  it('offers a link for the clients that accept one, and the snippet for every client', () => {
    expect(values().filter((client) => mcpConfigurations(client, url).some((setup) => setup.install))).toEqual([
      'claude',
      'cursor',
      'vscode',
      'kiro',
      'goose',
    ]);
  });

  it('carries the configuration each client needs to sign in', () => {
    const cursor = install('cursor');
    expect(cursor.protocol + cursor.host + cursor.pathname).toBe('cursor:anysphere.cursor-deeplink/mcp/install');
    expect(cursor.searchParams.get('name')).toBe('corfedo');
    expect(JSON.parse(atob(cursor.searchParams.get('config')!))).toEqual({
      url,
      auth: { CLIENT_ID: 'https://cursor.com/oauth/mcp-client.json' },
    });
    const kiro = install('kiro');
    expect(kiro.protocol + kiro.host + kiro.pathname).toBe('kiro:kiro.mcp/add');
    expect(JSON.parse(kiro.searchParams.get('config')!)).toEqual({
      url,
      oauth: { clientMetadataUrl: 'https://clients.corfedo.ai/kiro.json' },
    });
    const vscode = mcpConfigurations('vscode', url)[0].install!.href;
    expect(vscode.startsWith('vscode:mcp/install?')).toBe(true);
    expect(JSON.parse(decodeURIComponent(vscode.slice('vscode:mcp/install?'.length)))).toEqual({ name: 'corfedo', type: 'http', url });
    expect(Object.fromEntries(install('goose').searchParams)).toEqual({ url, type: 'streamable_http', id: 'corfedo', name: 'Corfedo' });
  });

  it("opens Claude's connector dialog for a member and for an Owner", () => {
    expect([install('claude', 0), install('claude', 1)].map((link) => link.origin + link.pathname)).toEqual([
      'https://claude.ai/customize/connectors',
      'https://claude.ai/admin-settings/connectors',
    ]);
    expect(Object.fromEntries(install('claude').searchParams)).toEqual({
      modal: 'add-custom-connector',
      connectorName: 'Corfedo',
      connectorUrl: url,
    });
  });
});

function values() {
  return mcpClients.map((client) => client.value);
}
