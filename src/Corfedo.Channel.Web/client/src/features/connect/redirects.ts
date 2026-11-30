import { redirect } from '@tanstack/react-router';
import type { McpClient } from './channels';

/** `/connect/mcp` opens Connect with the same client. */
export function connectMcpRedirect({ search }: { search: { client?: McpClient } }): never {
  throw redirect({ to: '/connect', search, replace: true });
}

/** `/account/keys` opens the caller's connections. */
export function apiKeysRedirect(): never {
  throw redirect({ to: '/account/connections', replace: true });
}
