import type {
  BrowserSignInConfiguration,
  BrowserSignInConnection,
  BrowserSignInConnectionData,
  BrowserSignInConnectionResponses,
  BrowserSignInConnectionsData,
  BrowserSignInConnectionsResponses,
  BrowserSignInConnectionSummary,
} from '../../api/generated';
import { get, type ExampleRoute } from '../example/client';
import { ago, company, days, exampleId, hours } from './example';
import { maya } from './people';

export const okta = exampleId('a0c0b100', 1);
const github = exampleId('a0c0b100', 2),
  entra = exampleId('a0c0b100', 3);
export const connectionIds = [okta, github, entra];
const callback = (connectionId: string) => `https://corfedo.${company.domain}/sign-in/callback/${connectionId}`;

const oktaConfiguration = (conditions: BrowserSignInConfiguration['conditions']): BrowserSignInConfiguration => ({
  issuer: 'https://acme.okta.example',
  clientId: '0oa8c2r1xkQ7aBcD5d7',
  scopes: ['openid', 'email', 'profile', 'groups'],
  template: 'Okta',
  subjectMapping: 'Subject',
  emailClaim: 'email',
  displayNameClaim: 'name',
  groupsClaim: 'groups',
  groupsClaimAbsent: 'NoGroups',
  conditions,
});

/**
 * Okta is the preferred connection and places people in the engineering groups by their Okta groups; it also provisions them (provisioning.ts).
 * Its pending change, which also admits the contractors' Okta group, passed a test and waits for activation. Contractors in the open-source
 * program sign in with GitHub. An Entra ID connection from an acquisition stays disabled.
 */
function exampleConnections(): BrowserSignInConnection[] {
  const summary = (connectionId: string, fields: Omit<BrowserSignInConnectionSummary, 'connectionId'>) => ({ connectionId, ...fields });
  return [
    {
      connection: summary(okta, {
        name: 'Okta',
        state: 'Enabled',
        managed: false,
        allowed: true,
        preferred: true,
        template: 'Okta',
        issuer: 'https://acme.okta.example',
        hasCandidate: true,
        revision: '14',
        readsGroups: true,
      }),
      working: { revision: '12', configuration: oktaConfiguration([{ claim: 'groups', kind: 'Contains', value: 'corfedo-users' }]) },
      candidate: {
        revision: '14',
        configuration: oktaConfiguration([
          { claim: 'groups', kind: 'Contains', value: 'corfedo-users' },
          { claim: 'email', kind: 'Contains', value: `@${company.domain}` },
        ]),
      },
      lastTest: {
        revision: '14',
        testedAt: ago(40),
        testerActorId: maya.actorId,
        subject: '00u1f9z7qkWm3x9Ab5d7',
        email: maya.email,
        displayName: maya.name,
        actorId: maya.actorId,
        resolvedToTester: true,
        admitted: true,
        keepsAdministrator: true,
        groups: [
          { groupId: exampleId('a0c0ab00', 10), name: 'Engineering' },
          { groupId: exampleId('a0c0ab00', 6), name: 'Platform' },
        ],
        unmappedGroupValues: ['corfedo-users', 'okta-admins'],
      },
      identityMigration: false,
      membersOnlyThroughConnection: 1376,
      clientConnectionCount: 2210,
      callbackUrl: callback(okta),
    },
    {
      connection: summary(github, {
        name: 'GitHub (contractors)',
        state: 'Enabled',
        managed: false,
        allowed: true,
        preferred: false,
        template: 'Generic',
        issuer: `https://login.${company.domain}/realms/github`,
        hasCandidate: false,
        revision: '5',
        readsGroups: false,
      }),
      working: {
        revision: '5',
        configuration: {
          issuer: `https://login.${company.domain}/realms/github`,
          clientId: 'corfedo',
          scopes: ['openid', 'email', 'profile'],
          template: 'Generic',
          subjectMapping: 'Subject',
          emailClaim: 'email',
          displayNameClaim: 'preferred_username',
          conditions: [{ claim: 'groups', kind: 'Contains', value: 'acme-contractors' }],
        },
      },
      lastTest: {
        revision: '5',
        testedAt: ago(41 * days),
        testerActorId: maya.actorId,
        subject: 'f3b0c9e2-5a71-4c1e-9d2b-0e8f6a4c7d31',
        resolvedToTester: false,
        admitted: true,
        keepsAdministrator: false,
        unmappedGroupValues: [],
      },
      identityMigration: false,
      membersOnlyThroughConnection: 36,
      clientConnectionCount: 41,
      callbackUrl: callback(github),
    },
    {
      connection: summary(entra, {
        name: 'Entra ID (Initech)',
        state: 'Disabled',
        managed: false,
        allowed: false,
        preferred: false,
        template: 'EntraId',
        issuer: 'https://login.microsoftonline.com/7d1f3c2a-9e44-4b8f-a1c6-2f5e8d0b4a93/v2.0',
        hasCandidate: false,
        revision: '9',
        readsGroups: false,
      }),
      working: {
        revision: '9',
        configuration: {
          issuer: 'https://login.microsoftonline.com/7d1f3c2a-9e44-4b8f-a1c6-2f5e8d0b4a93/v2.0',
          clientId: '5b8e1f0c-3d2a-4e6b-9c7f-1a0d2e4b6c8f',
          scopes: ['openid', 'email', 'profile'],
          template: 'EntraId',
          subjectMapping: 'EntraObjectId',
          emailClaim: 'email',
          displayNameClaim: 'name',
          conditions: [],
        },
      },
      lastTest: {
        revision: '9',
        testedAt: ago(96 * days + 3 * hours),
        testerActorId: maya.actorId,
        subject: '2c9d7e1f-8a3b-4c5d-9e0f-1a2b3c4d5e6f',
        resolvedToTester: false,
        admitted: true,
        keepsAdministrator: false,
        unmappedGroupValues: [],
      },
      identityMigration: false,
      membersOnlyThroughConnection: 0,
      clientConnectionCount: 0,
      callbackUrl: callback(entra),
    },
  ];
}

export const signInRoutes = (): ExampleRoute[] => [
  get<BrowserSignInConnectionsData, BrowserSignInConnectionsResponses>('/web-api/settings/sign-in', () => ({
    connections: exampleConnections().map((x) => x.connection),
    accessRevision: '42',
  })),
  get<BrowserSignInConnectionData, BrowserSignInConnectionResponses>('/web-api/settings/sign-in/{connectionId}', ({ path }) => {
    const entry = exampleConnections().find((x) => x.connection.connectionId === path.connectionId);
    if (!entry) throw new Error('This connection does not exist in the example workspace.');
    return entry;
  }),
];
