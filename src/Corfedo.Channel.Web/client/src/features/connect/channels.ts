import { createElement } from 'react';
import type { BrowserClientAccess } from '../../api/generated';
import { PlugIcon } from 'lucide-react';
import { BrandMark } from '../../components/corfedo/brand/BrandMark';
import type { MarkName } from '../../components/corfedo/brand/marks';
import type { Tile } from '../../components/corfedo/SelectableTiles';
import { oneOf } from '../../routes/search';

const mark = (name: MarkName) => createElement(BrandMark, { mark: name, className: 'size-4' });

/** The sign-in step for clients that open the browser on their first call to Corfedo. */
const signInOnFirstCall =
  'The first time your client calls Corfedo, a browser window opens. Sign in and approve access for this workspace.';

/** One way to add Corfedo to a client, such as its app or its CLI, with its own steps. */
export type McpSetup = {
  /** The setup's name in the switch shown when a client has more than one. */
  label: string;
  /** A link that opens the client with Corfedo filled in, for the reader to confirm, and its button text. */
  install?: { label: string; href: (url: string) => string };
  /** Names where the configuration goes, for the snippet frame. */
  title: string;
  /** One line on where to put the snippet. */
  where: string;
  /** Syntax highlighting language label for `code`. */
  language: string;
  code: (url: string) => string;
  /** How sign-in starts, and a command that starts it. */
  signIn: string;
  signInCommand?: string;
  /** The client loads the skills that `npx skills add` installs, so the setup offers the Corfedo skill. */
  skill?: true;
};

type ClientSetup = Tile<string> & {
  setups: readonly McpSetup[];
  /** The client's line in the setup prompt, naming the endpoint `<endpoint>`; clients without one are not listed there. */
  prompt?: string;
  /** The client's name in the workspace's client catalogue; clients without one stand for custom client IDs. */
  catalogue?: string;
};

const server = (url: string) => ({ type: 'http', url });
/** Cursor signs in with its published metadata document only when it is configured as the static client ID. */
const cursorClientId = 'https://cursor.com/oauth/mcp-client.json';
/** Kiro publishes no metadata document and signs in with Corfedo's document for it when it is configured as the metadata URL. */
const kiroClientMetadataUrl = 'https://clients.corfedo.ai/kiro.json';

const cursorServer = (url: string) => ({ url, auth: { CLIENT_ID: cursorClientId } });
const cursorConfig = (url: string) => JSON.stringify({ mcpServers: { corfedo: cursorServer(url) } }, null, 2);
const kiroServer = (url: string) => ({ url, oauth: { clientMetadataUrl: kiroClientMetadataUrl } });
const kiroConfig = (url: string) => JSON.stringify({ mcpServers: { corfedo: kiroServer(url) } }, null, 2);
const claudeConnector = (path: string) => (url: string) =>
  `https://claude.ai/${path}?${new URLSearchParams({ modal: 'add-custom-connector', connectorName: 'Corfedo', connectorUrl: url })}`;
const base64 = (text: string) => btoa(String.fromCharCode(...new TextEncoder().encode(text)));

/**
 * MCP clients with their logo, the tile line naming where their configuration goes, and their setups for the installation's MCP
 * endpoint; every client signs in through the browser. Install links fill in the configuration the snippet shows.
 */
const clients = [
  {
    value: 'claude-code',
    catalogue: 'claude-code',
    label: 'Claude Code',
    icon: mark('claude-code'),
    line: 'One terminal command',
    setups: [
      {
        label: 'Claude Code',
        skill: true,
        title: 'Terminal',
        where: 'Run in the project where you use Claude Code.',
        language: 'shell',
        code: (url) => `claude mcp add --transport http corfedo ${url}`,
        signIn:
          'In Claude Code, run /mcp, select corfedo and choose Authenticate. Sign in and approve access for this workspace in the browser window that opens.',
      },
    ],
    prompt: 'claude mcp add --transport http corfedo <endpoint>',
  },
  {
    value: 'claude',
    catalogue: 'claude',
    label: 'Claude',
    icon: mark('claude'),
    line: 'Custom connector',
    setups: [
      {
        label: 'Your account',
        install: { label: 'Add to Claude', href: claudeConnector('customize/connectors') },
        title: 'Connector URL',
        where:
          'Select Add to Claude, or add a custom connector under Customize › Connectors with this URL. Claude connects from Anthropic’s servers, so this address must be reachable from the internet.',
        language: 'text',
        code: (url) => url,
        signIn: 'Select Connect on the Corfedo connector. Sign in and approve access for this workspace in the browser window that opens.',
      },
      {
        label: 'Your organization',
        install: { label: 'Add for your organization', href: claudeConnector('admin-settings/connectors') },
        title: 'Connector URL',
        where:
          'On Team and Enterprise plans an Owner adds Corfedo for everyone under Organization settings › Connectors. Claude connects from Anthropic’s servers, so this address must be reachable from the internet.',
        language: 'text',
        code: (url) => url,
        signIn: 'Each member selects Connect on the Corfedo connector and signs in with their own account.',
      },
    ],
  },
  {
    value: 'cursor',
    catalogue: 'cursor',
    label: 'Cursor',
    icon: mark('cursor'),
    line: '.cursor/mcp.json',
    setups: [
      {
        label: 'Cursor',
        skill: true,
        install: {
          label: 'Add to Cursor',
          href: (url) =>
            `cursor://anysphere.cursor-deeplink/mcp/install?${new URLSearchParams({ name: 'corfedo', config: base64(JSON.stringify(cursorServer(url))) })}`,
        },
        title: '.cursor/mcp.json',
        where:
          'Select Add to Cursor for every project, or add this to the project or to ~/.cursor/mcp.json. The client ID is Cursor’s published identity, and without it Cursor cannot sign in.',
        language: 'json',
        code: cursorConfig,
        signIn: signInOnFirstCall,
      },
      {
        label: 'Cursor CLI',
        skill: true,
        title: '.cursor/mcp.json',
        where:
          'The CLI reads Cursor’s configuration. Add this to the project or to ~/.cursor/mcp.json. The client ID is Cursor’s published identity, and without it the CLI cannot sign in.',
        language: 'json',
        code: cursorConfig,
        signIn: 'Run this command, then sign in and approve access for this workspace in the browser window that opens.',
        signInCommand: 'cursor-agent mcp login corfedo',
      },
    ],
    prompt: `.cursor/mcp.json → mcpServers.corfedo.url, with auth.CLIENT_ID "${cursorClientId}"`,
  },
  {
    value: 'vscode',
    catalogue: 'vscode',
    label: 'VS Code',
    icon: mark('vscode'),
    line: '.vscode/mcp.json',
    setups: [
      {
        label: 'VS Code',
        skill: true,
        install: {
          label: 'Add to VS Code',
          href: (url) => `vscode:mcp/install?${encodeURIComponent(JSON.stringify({ name: 'corfedo', ...server(url) }))}`,
        },
        title: '.vscode/mcp.json',
        where: 'Select Add to VS Code for every workspace, or add this to the workspace and start the server from the MCP view.',
        language: 'json',
        code: (url) => JSON.stringify({ servers: { corfedo: server(url) } }, null, 2),
        signIn: signInOnFirstCall,
      },
    ],
    prompt: '.vscode/mcp.json → servers.corfedo',
  },
  {
    value: 'codex',
    catalogue: 'codex',
    label: 'Codex',
    icon: mark('codex'),
    line: '~/.codex/config.toml',
    setups: [
      {
        label: 'Codex',
        skill: true,
        title: '~/.codex/config.toml',
        where: 'Add to your Codex configuration.',
        language: 'toml',
        code: (url) => `[mcp_servers.corfedo]\nurl = "${url}"`,
        signIn: signInOnFirstCall,
      },
    ],
    prompt: '~/.codex/config.toml → [mcp_servers.corfedo]',
  },
  {
    value: 'antigravity',
    catalogue: 'antigravity',
    label: 'Antigravity',
    icon: mark('antigravity'),
    line: '.agents/mcp_config.json',
    setups: [
      {
        label: 'Antigravity',
        skill: true,
        title: '.agents/mcp_config.json',
        where: 'Add to the project, or to ~/.gemini/config/mcp_config.json for every project.',
        language: 'json',
        code: (url) => JSON.stringify({ mcpServers: { corfedo: { serverUrl: url } } }, null, 2),
        signIn:
          'Select Authenticate under Agent settings › Customizations. Sign in and approve access for this workspace in the browser window that opens.',
      },
    ],
    prompt: '.agents/mcp_config.json → mcpServers.corfedo.serverUrl',
  },
  {
    value: 'copilot-cli',
    catalogue: 'copilot-cli',
    label: 'Copilot CLI',
    icon: mark('copilot-cli'),
    line: 'One terminal command',
    setups: [
      {
        label: 'Copilot CLI',
        skill: true,
        title: 'Terminal',
        where: 'Run once.',
        language: 'shell',
        code: (url) => `copilot mcp add --transport http corfedo ${url}`,
        signIn: 'Start Copilot CLI and sign in when it asks. Approve access for this workspace in the browser window that opens.',
      },
    ],
    prompt: 'copilot mcp add --transport http corfedo <endpoint>',
  },
  {
    value: 'kiro',
    catalogue: 'kiro',
    label: 'Kiro',
    icon: mark('kiro'),
    line: '.kiro/settings/mcp.json',
    setups: [
      {
        label: 'Kiro',
        install: {
          label: 'Add to Kiro',
          href: (url) => `kiro://kiro.mcp/add?${new URLSearchParams({ name: 'corfedo', config: JSON.stringify(kiroServer(url)) })}`,
        },
        title: '.kiro/settings/mcp.json',
        where:
          'Select Add to Kiro for every project, or add this to the project or to ~/.kiro/settings/mcp.json. The metadata URL is Corfedo’s identity for Kiro, and without it Kiro cannot sign in.',
        language: 'json',
        code: kiroConfig,
        signIn:
          'Kiro does not open sign-in by itself. Open a folder, select Kiro in the activity bar, then right-click corfedo under MCP Servers and choose Reauthenticate. Sign in and approve access for this workspace in the browser window that opens.',
      },
      {
        label: 'Kiro CLI',
        skill: true,
        title: '.kiro/settings/mcp.json',
        where:
          'The CLI reads Kiro’s configuration. Add this to the project or to ~/.kiro/settings/mcp.json. The metadata URL is Corfedo’s identity for Kiro, and without it the CLI cannot sign in.',
        language: 'json',
        code: kiroConfig,
        signIn:
          'When Kiro CLI first loads Corfedo, it prints a sign-in link and copies it. Open the link, sign in and approve access for this workspace.',
      },
    ],
    prompt: `.kiro/settings/mcp.json → mcpServers.corfedo.url, with oauth.clientMetadataUrl "${kiroClientMetadataUrl}"`,
  },
  {
    value: 'goose',
    catalogue: 'goose',
    label: 'Goose',
    icon: mark('goose'),
    line: 'config.yaml',
    setups: [
      {
        label: 'Goose',
        skill: true,
        install: {
          label: 'Add to Goose',
          href: (url) => `goose://extension?${new URLSearchParams({ url, type: 'streamable_http', id: 'corfedo', name: 'Corfedo' })}`,
        },
        title: '~/.config/goose/config.yaml',
        where: 'Select Add to Goose, or add this extension to your Goose configuration. The Goose app and CLI both read it.',
        language: 'yaml',
        code: (url) =>
          `extensions:\n  corfedo:\n    enabled: true\n    type: streamable_http\n    name: Corfedo\n    uri: ${url}\n    timeout: 300`,
        signIn: signInOnFirstCall,
      },
    ],
    prompt: '~/.config/goose/config.yaml → extensions.corfedo, with type streamable_http and uri <endpoint>',
  },
  {
    value: 'generic',
    label: 'Other MCP client',
    icon: createElement(PlugIcon, { className: 'size-4 shrink-0 text-foreground', 'aria-hidden': true }),
    line: 'Streamable HTTP',
    setups: [
      {
        label: 'Other MCP client',
        title: 'MCP configuration',
        where: 'Use the streamable HTTP transport with OAuth sign-in.',
        language: 'json',
        code: (url) => JSON.stringify({ mcpServers: { corfedo: server(url) } }, null, 2),
        signIn: signInOnFirstCall,
      },
    ],
  },
] as const satisfies readonly ClientSetup[];

export const mcpClients: readonly (Tile<McpClient> & Pick<ClientSetup, 'prompt' | 'catalogue'>)[] = clients;

export type McpClient = (typeof clients)[number]['value'];
/** `/connect` and `/connect/mcp`: the selected MCP client. */
export const clientSearch = (search: Record<string, unknown>): { client?: McpClient } => ({
  client: oneOf(
    mcpClients.map((client) => client.value),
    search.client,
  ),
});

/** A client's setup for the installation's MCP endpoint, filled in. */
export type McpConfiguration = Omit<McpSetup, 'install' | 'code'> & { install?: { label: string; href: string }; code: string };

/**
 * The client's setups for the installation's MCP endpoint, in switch order: the app before its CLI. `language` is the syntax
 * highlighting language label for `code`.
 */
export function mcpConfigurations(client: McpClient, url: string): McpConfiguration[] {
  const setups: readonly McpSetup[] = clients.find((item) => item.value === client)!.setups;
  return setups.map(({ install, code, ...setup }) => ({
    ...setup,
    code: code(url),
    install: install && { label: install.label, href: install.href(url) },
  }));
}

/**
 * The clients the workspace admits, in tile order: none while MCP is off, every client when all are allowed, and otherwise the selected
 * catalogue clients plus Other MCP client when custom client IDs are selected.
 */
export function admittedClients(access: Omit<BrowserClientAccess, 'apiEnabled'>) {
  if (!access.mcpEnabled) return [];
  if (access.mcpClients === 'All') return mcpClients;
  return mcpClients.filter((client) =>
    client.catalogue ? access.selectedCatalogueClients.includes(client.catalogue) : access.customClientsSelected,
  );
}

/** The selected client among `options`: the `client` search parameter, then the last local choice, then the first option. */
export function resolveMcpClient(
  options: readonly { value: McpClient }[],
  fromUrl: McpClient | undefined,
  remembered: string | null,
): McpClient | undefined {
  return [fromUrl, remembered].map((value) => options.find((item) => item.value === value)?.value).find(Boolean) ?? options[0]?.value;
}
