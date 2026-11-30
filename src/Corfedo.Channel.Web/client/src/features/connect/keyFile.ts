import type { ApiKeyPublicKey, BrowserApiKeyCreated, BrowserPersonalApiKeyCreate } from '../../api/generated';
import type { ApiKeyDraft } from './ApiKeyForm';

/** A private P-256 JWK as written into the key file: `kid` is the RFC 7638 thumbprint of the public coordinates. */
export type PrivateKeyJwk = { kty: 'EC'; crv: 'P-256'; kid: string; x: string; y: string; d: string };

export type KeyFile = {
  type: 'corfedo_api_key';
  apiBaseUri: string;
  clientId: string;
  clientConnectionId: string;
  tenantId: string;
  actorId: string;
  key: PrivateKeyJwk;
};

/**
 * Generates the API key pair in the browser. The private scalar is exported once for the key file and then exists
 * only in the returned object; the server receives `publicKey` alone.
 */
export async function generateApiKey(): Promise<{ publicKey: ApiKeyPublicKey; privateKey: PrivateKeyJwk }> {
  const pair = await crypto.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, true, ['sign', 'verify']);
  const jwk = await crypto.subtle.exportKey('jwk', pair.privateKey);
  if (jwk.kty !== 'EC' || jwk.crv !== 'P-256' || !jwk.x || !jwk.y || !jwk.d) throw new Error('The browser produced an unexpected key.');
  return {
    publicKey: { kty: 'EC', crv: 'P-256', x: jwk.x, y: jwk.y },
    privateKey: { kty: 'EC', crv: 'P-256', kid: await thumbprint(jwk.x, jwk.y), x: jwk.x, y: jwk.y, d: jwk.d },
  };
}

/** RFC 7638 JWK thumbprint of an EC public key: SHA-256 over the required members in lexicographic order, base64url. */
export async function thumbprint(x: string, y: string) {
  const canonical = JSON.stringify({ crv: 'P-256', kty: 'EC', x, y });
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(canonical));
  return base64Url(new Uint8Array(digest));
}

/** Builds the key file from the creation response, or from the key's connection after a rotation. */
export function buildKeyFile(
  created: Pick<BrowserApiKeyCreated, 'apiBaseUri' | 'clientId' | 'clientConnectionId' | 'tenantId' | 'actorId'>,
  privateKey: PrivateKeyJwk,
): KeyFile {
  return {
    type: 'corfedo_api_key',
    apiBaseUri: created.apiBaseUri,
    clientId: created.clientId,
    clientConnectionId: created.clientConnectionId,
    tenantId: created.tenantId,
    actorId: created.actorId,
    key: privateKey,
  };
}

/** `corfedo-<label-slug>-<clientId>.json`; the slug keeps ASCII letters and digits. */
export function keyFileName(label: string, clientId: string) {
  const slug = label
    .normalize('NFKD')
    .replace(/\p{M}/gu, '')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '')
    .slice(0, 40);
  return `corfedo-${slug ? slug + '-' : ''}${clientId}.json`;
}

function base64Url(bytes: Uint8Array) {
  let binary = '';
  for (const byte of bytes) binary += String.fromCharCode(byte);
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

/** The creation request for a draft; only the public key leaves the browser. */
export function creationBody(draft: ApiKeyDraft, publicKey: ApiKeyPublicKey): BrowserPersonalApiKeyCreate {
  return {
    label: draft.label,
    capabilities: draft.capabilities,
    expiresAt: draft.expiresAt.toISOString(),
    publicKey,
    repositorySelection: { mode: draft.repositories.mode, repositoryIds: draft.repositories.mode === 'Only' ? draft.repositories.ids : [] },
    networks: draft.networks,
  };
}
