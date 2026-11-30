import type {
  BrowserAiClientAgentsData,
  BrowserAiClientAgentsResponses,
  BrowserAiClientAgentStatusData,
  BrowserAiClientAgentStatusResponses,
  BrowserClientPolicy,
  BrowserClientPolicyData,
  BrowserClientPolicyResponses,
  BrowserNetworkPolicyData,
  BrowserNetworkPolicyResponses,
} from '../../api/generated';
import { get, type ExampleRoute } from '../example/client';
import { exampleProfileIds } from './aiSettings';
import { company } from './example';

/** The installation's client catalogue (`ClientPolicies` in the contracts). */
const catalogue: BrowserClientPolicy['catalogue'] = [
  { name: 'claude-code', displayName: 'Claude Code', clientIds: ['https://claude.ai/oauth/claude-code-client-metadata'] },
  { name: 'cursor', displayName: 'Cursor', clientIds: ['https://cursor.com/oauth/mcp-client.json'] },
  { name: 'codex', displayName: 'OpenAI Codex', clientIds: ['https://chatgpt.com/oauth/codex/client.json'] },
  { name: 'vscode', displayName: 'Visual Studio Code', clientIds: ['https://vscode.dev/oauth/client-metadata.json'] },
  { name: 'antigravity', displayName: 'Antigravity', clientIds: ['https://antigravity.google/oauth/client-metadata.json'] },
];

/** The CLI, the SDKs and API keys may connect; members sign in only Claude Code, VS Code and the internal review bot, so Cursor is refused. */
export const settingsRoutes = (): ExampleRoute[] => [
  get<BrowserClientPolicyData, BrowserClientPolicyResponses>('/web-api/client-policy', () => ({
    apiAccess: 'AllMembers',
    apiGroups: [],
    mcpAccess: 'AllMembers',
    mcpGroups: [],
    callerGroups: [],
    mcpClients: 'Selected',
    catalogue,
    revision: '9',
    selectedMcpClients: ['claude-code', 'vscode', `https://tools.${company.domain}/oauth/review-bot.json`],
  })),
  get<BrowserAiClientAgentsData, BrowserAiClientAgentsResponses>('/web-api/ai/client-agents', () => ({
    api: { enabled: true, profileId: exampleProfileIds.fast },
    mcp: { enabled: true, profileId: exampleProfileIds.default },
    revision: '4',
  })),
  get<BrowserAiClientAgentStatusData, BrowserAiClientAgentStatusResponses>('/web-api/ai/client-agents/status', () => ({
    api: true,
    mcp: true,
  })),
  /** Requests come from the offices, the VPN and the CI runners; the administrator viewing the page is in an office. */
  get<BrowserNetworkPolicyData, BrowserNetworkPolicyResponses>('/web-api/network-policy', () => ({
    revision: '3',
    currentAddress: '203.0.113.24',
    networks: ['203.0.113.0/24', '198.51.100.0/25', '192.0.2.64/26', '2001:db8:ac:e::/64'],
  })),
];
