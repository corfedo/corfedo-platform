import type { BrowserClientConnection } from '../../api/generated';

/** The host of a client ID URL (a client ID metadata document such as `https://claude.ai/oauth/claude-code-client-metadata`), or the client ID itself. */
export function clientHost(clientId: string) {
  try {
    return new URL(clientId).host || clientId;
  } catch {
    return clientId;
  }
}

/**
 * The connection's name: an API key's label, or a signed-in client's name from the server (its catalogue name or the name its metadata
 * document gives), else the host of its client ID.
 */
export function connectionName(connection: BrowserClientConnection) {
  return connection.kind === 'ApiKey' ? connection.label || connection.clientId : connection.clientName || clientHost(connection.clientId);
}

/** What stops working when the connection is revoked. */
export function revokeConsequence(connection: BrowserClientConnection) {
  return connection.kind === 'ApiKey'
    ? 'Scripts and services using this key fail immediately, including tokens already issued with it.'
    : 'The client is signed out of this workspace and must sign in again to use Corfedo.';
}
