import type { mcpClients } from './channels';
import type { Installation } from './installation';

/**
 * The prompt a developer pastes into their coding agent so that the agent adds Corfedo to its own configuration. It names the
 * workspace and the MCP endpoint, lists the `admitted` clients' configuration and contains no credential.
 */
export function setupPrompt(installation: Pick<Installation, 'mcpUrl'>, workspaceName: string, admitted: typeof mcpClients) {
  const clients = admitted.flatMap((client) => (client.prompt ? [`   - ${client.label}: ${client.prompt}`] : []));
  return [
    'Set up Corfedo code search for this project.',
    '',
    `Corfedo workspace: ${workspaceName}`,
    `MCP endpoint: ${installation.mcpUrl}`,
    '',
    '1. Add the endpoint as an MCP server named "corfedo" using',
    '   streamable HTTP, in the way your tool expects:',
    ...clients,
    '2. Reload your MCP servers so the new one is picked up. On the',
    '   first call a browser window opens. Tell me to sign in and',
    '   approve access for this workspace.',
    '3. Verify: use Corfedo to find where a public symbol from',
    '   this repository is used in other repositories, and show',
    '   me the result.',
    "4. Suggest one line for this project's agent instructions",
    '   that says when to use Corfedo instead of local grep.',
    '',
  ].join('\n');
}
