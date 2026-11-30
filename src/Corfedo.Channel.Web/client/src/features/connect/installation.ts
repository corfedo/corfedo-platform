import { docsUrl } from './docs';

/**
 * Connection values shown on the Connect pages. The page is served on its workspace's canonical origin, which is the token
 * issuer; the API and MCP resources are paths below it.
 */
export type Installation = { mcpUrl: string; apiBaseUrl: string; issuer: string; audience: string; docsUrl: string };

const origin = window.location.origin;

export const installation: Installation = {
  mcpUrl: `${origin}/mcp`,
  apiBaseUrl: `${origin}/api/v1`,
  issuer: `${origin}/`,
  audience: `${origin}/api`,
  docsUrl,
};
