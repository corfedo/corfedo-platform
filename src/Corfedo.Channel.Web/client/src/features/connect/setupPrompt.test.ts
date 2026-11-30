import { describe, expect, it } from 'vitest';
import { mcpClients } from './channels';
import { setupPrompt } from './setupPrompt';

describe('setup prompt', () => {
  const prompt = setupPrompt({ mcpUrl: 'https://acme.corfedo.test/mcp' }, 'Acme', mcpClients);

  it('names the workspace and the MCP endpoint', () => {
    expect(prompt).toContain('Corfedo workspace: Acme\n');
    expect(prompt).toContain('MCP endpoint: https://acme.corfedo.test/mcp\n');
  });

  it('lists one line per named client from the client configuration', () => {
    expect(prompt.split('\n').filter((line) => line.startsWith('   - '))).toEqual([
      '   - Claude Code: claude mcp add --transport http corfedo <endpoint>',
      '   - Cursor: .cursor/mcp.json → mcpServers.corfedo.url, with auth.CLIENT_ID "https://cursor.com/oauth/mcp-client.json"',
      '   - VS Code: .vscode/mcp.json → servers.corfedo',
      '   - Codex: ~/.codex/config.toml → [mcp_servers.corfedo]',
      '   - Antigravity: .agents/mcp_config.json → mcpServers.corfedo.serverUrl',
      '   - Copilot CLI: copilot mcp add --transport http corfedo <endpoint>',
      '   - Kiro: .kiro/settings/mcp.json → mcpServers.corfedo.url, with oauth.clientMetadataUrl "https://clients.corfedo.ai/kiro.json"',
      '   - Goose: ~/.config/goose/config.yaml → extensions.corfedo, with type streamable_http and uri <endpoint>',
    ]);
  });

  it('lists only the admitted clients', () => {
    const admitted = mcpClients.filter((client) => client.value === 'cursor');
    expect(
      setupPrompt({ mcpUrl: 'https://acme.corfedo.test/mcp' }, 'Acme', admitted)
        .split('\n')
        .filter((line) => line.startsWith('   - ')),
    ).toEqual(['   - Cursor: .cursor/mcp.json → mcpServers.corfedo.url, with auth.CLIENT_ID "https://cursor.com/oauth/mcp-client.json"']);
  });

  it('contains no credential', () => {
    expect(prompt).not.toMatch(/token|secret|key|password|Bearer/i);
  });
});
