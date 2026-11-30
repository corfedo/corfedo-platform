import { describe, expect, it } from 'vitest';
import type { BrowserApiKeyCreated } from '../../api/generated';
import { buildKeyFile, creationBody, generateApiKey, keyFileName, thumbprint } from './keyFile';

describe('API key file', () => {
  it('computes the RFC 7638 thumbprint', async () => {
    // The EC public key from RFC 7517 appendix A.1; the digest is SHA-256 over its canonical member order, computed independently.
    const x = 'f83OJ3D2xF1Bg8vub9tLe1gHMzV76e8Tus9uPHvRVEU';
    const y = 'x_FEzRu9m36HLN_tue659LNpXW6pCyStikYjKIWI5a0';
    expect(await thumbprint(x, y)).toBe('oKIywvGUpTVTyxMQ3bwIIeQUudfr_CkLMjCE19ECD-U');
  });

  it('generates a P-256 pair whose kid matches the public coordinates', async () => {
    const { publicKey, privateKey } = await generateApiKey();
    expect(publicKey).toEqual({ kty: 'EC', crv: 'P-256', x: privateKey.x, y: privateKey.y });
    expect(privateKey.kid).toBe(await thumbprint(privateKey.x, privateKey.y));
    expect(privateKey.d).toMatch(/^[A-Za-z0-9_-]{43}$/);
    expect(publicKey).not.toHaveProperty('d');
  });

  it('builds the strict key-file object from the creation response', async () => {
    const { privateKey } = await generateApiKey();
    const created: BrowserApiKeyCreated = {
      clientConnectionId: 'c',
      clientId: 'ck_1',
      keyId: privateKey.kid,
      tenantId: 't',
      actorId: 'a',
      apiBaseUri: 'https://corfedo.example/',
      label: 'CI',
      capabilities: [],
      revision: 'r',
    };
    const file = buildKeyFile(created, privateKey);
    expect(Object.keys(file)).toEqual(['type', 'apiBaseUri', 'clientId', 'clientConnectionId', 'tenantId', 'actorId', 'key']);
    expect(Object.keys(file.key)).toEqual(['kty', 'crv', 'kid', 'x', 'y', 'd']);
  });

  it('names the file from the label slug and client ID', () => {
    expect(keyFileName('Billing worker / CI', 'ck_7Q2m')).toBe('corfedo-billing-worker-ci-ck_7Q2m.json');
    expect(keyFileName('Zażółć', 'ck_1')).toBe('corfedo-zazo-c-ck_1.json');
    expect(keyFileName('***', 'ck_1')).toBe('corfedo-ck_1.json');
  });

  it('sends only the public key and the selected IDs in the creation request', async () => {
    const { publicKey } = await generateApiKey();
    const expiresAt = new Date('2027-01-12T10:00:00Z');
    const body = creationBody(
      {
        label: 'CI',
        capabilities: ['corfedo:repositories:code:read'],
        expiresAt,
        repositories: { mode: 'Only', ids: ['1041'] },
        networks: ['203.0.113.0/24'],
      },
      publicKey,
    );
    expect(body).toEqual({
      label: 'CI',
      capabilities: ['corfedo:repositories:code:read'],
      expiresAt: '2027-01-12T10:00:00.000Z',
      publicKey,
      repositorySelection: { mode: 'Only', repositoryIds: ['1041'] },
      networks: ['203.0.113.0/24'],
    });
    expect(JSON.stringify(body)).not.toContain('"d"');
  });
});
