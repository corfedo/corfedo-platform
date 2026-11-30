import { describe, expect, it } from 'vitest';
import { isRedirect } from '@tanstack/react-router';
import type { BrowserClientConnection } from '../../api/generated';
import { clientHost, connectionName, revokeConsequence } from './connections';
import { apiKeysRedirect, connectMcpRedirect } from './redirects';

const connection = (kind: BrowserClientConnection['kind'], clientId: string, label?: string, clientName?: string) =>
  ({ kind, clientId, label, clientName }) as BrowserClientConnection;

describe('connections', () => {
  it('takes the host of a client ID URL, or the client ID', () => {
    expect(clientHost('https://claude.ai/oauth/claude-code-client-metadata')).toBe('claude.ai');
    expect(clientHost('3f1c9a7e-registered')).toBe('3f1c9a7e-registered');
  });

  it('names an API key by its label and a client by its server name, else its client ID host', () => {
    expect(connectionName(connection('ApiKey', 'key-client', 'CI deploy'))).toBe('CI deploy');
    expect(connectionName(connection('ApiKey', 'key-client'))).toBe('key-client');
    expect(connectionName(connection('Interactive', 'https://cursor.com/oauth/mcp-client.json', undefined, 'Cursor'))).toBe('Cursor');
    expect(connectionName(connection('Interactive', 'https://vscode.dev/oauth/client-metadata.json'))).toBe('vscode.dev');
  });

  it('says that a client must sign in again and that scripts using a key fail', () => {
    expect(revokeConsequence(connection('Interactive', 'c'))).toMatch(/must sign in again/);
    expect(revokeConsequence(connection('ApiKey', 'k'))).toMatch(/Scripts and services using this key fail/);
  });
});

describe('connection redirects', () => {
  const thrown = (run: () => never) => {
    try {
      run();
    } catch (error) {
      return error;
    }
  };

  it('sends /account/keys to /account/connections', () => {
    const result = thrown(apiKeysRedirect);
    expect(isRedirect(result) && result.options).toMatchObject({ to: '/account/connections', replace: true });
  });

  it('sends /connect/mcp to /connect, keeping the client', () => {
    const result = thrown(() => connectMcpRedirect({ search: { client: 'cursor' } }));
    expect(isRedirect(result) && result.options).toMatchObject({ to: '/connect', search: { client: 'cursor' }, replace: true });
  });
});
