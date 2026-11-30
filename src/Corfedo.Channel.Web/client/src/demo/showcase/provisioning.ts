import type {
  BrowserMemberDirectory,
  BrowserMemberStatus,
  BrowserScimDirectory,
  BrowserScimHandover,
  BrowserScimProvisioningData,
  BrowserScimProvisioningResponses,
} from '../../api/generated';
import { get, type ExampleRoute } from '../example/client';
import { ago, company, days, exampleId, hours } from './example';
import { chloe, ethan, isabela, jonas, kenji, maya, noah, wei, type Person } from './people';
import { connectionIds, okta } from './signin';

/** Okta's provisioning directory, which requires provisioning for everyone who signs in through Okta. */
export const oktaDirectory: BrowserMemberDirectory = {
  directoryId: exampleId('a0c0b400', 1),
  connectionId: okta,
  connectionName: 'Okta',
  preset: 'Okta',
};

/** Release managers is offered to the directory by its name, for Okta to take over when it sends a group of that name. */
export const offeredGroupId = exampleId('a0c0ab00', 22);
const offered: BrowserScimHandover = {
  groupId: offeredGroupId,
  groupName: 'Release managers',
  match: 'Name',
  createdAt: ago(2 * days + 5 * hours),
};
export const offer = { directory: oktaDirectory, match: offered.match, createdAt: offered.createdAt };

/** The groups Okta provisions: the on-call groups of site reliability and incident response. */
export const directoryGroupIds = new Set([18, 21].map((n) => exampleId('a0c0ab00', n)));

// Contractors sign in with GitHub, outside the directory. Okta has no user yet for two people who signed in through it before provisioning
// was required, deactivated one who left, and keeps one active whom an administrator suspended in Corfedo.
const outside = new Set([chloe, wei, isabela].map((x) => x.actorId));
const notProvisioned = new Set([kenji, ethan].map((x) => x.actorId));

/** Whether Okta's directory manages the person: everyone it provisioned. */
export function managedPerson(person: Person) {
  return !outside.has(person.actorId) && !notProvisioned.has(person.actorId);
}

/** The person's status in the example workspace. */
export function personStatus(person: Person): BrowserMemberStatus[] {
  if (notProvisioned.has(person.actorId)) return ['NotProvisioned'];
  if (person.actorId === jonas.actorId) return ['DirectoryDeactivated'];
  if (person.actorId === noah.actorId) return ['Suspended'];
  return ['Active'];
}

function directory(): BrowserScimDirectory {
  const { directoryId } = oktaDirectory;
  const url = `https://corfedo.${company.domain}/scim/v2/${directoryId}/`;
  const path = (relative: string) => new URL(relative, url).pathname;
  return {
    directoryId,
    preset: 'Okta',
    state: 'Required',
    revision: '9',
    url,
    createdAt: ago(65 * days),
    provenAt: ago(64 * days),
    provenByActorId: maya.actorId,
    proofCurrent: true,
    lastProof: { at: ago(64 * days), byActorId: maya.actorId, subject: '00u1f9z7qkWm3x9Ab5d7', matched: true },
    credentials: [{ credentialId: exampleId('a0c0b500', 1), createdAt: ago(63 * days), lastUsedAt: ago(4) }],
    users: 1371,
    stagedUsers: 0,
    inactiveUsers: 9,
    managedMembers: 1371,
    unprovisionedMembers: 6,
    lastRequestAt: ago(4),
    problems: [
      {
        cause: 'UserNameTaken',
        resourceKind: 'User',
        subjectName: `dana.kim@${company.domain}`,
        count: 14,
        firstAt: ago(26 * hours),
        lastAt: ago(12),
        method: 'POST',
        path: path('Users'),
        status: 409,
        scimType: 'uniqueness',
        detail: 'Another user has this userName.',
      },
      {
        cause: 'UnknownMember',
        resourceKind: 'Group',
        resourceId: exampleId('a0c0b600', 18),
        subjectName: 'Site reliability',
        count: 1,
        firstAt: ago(27 * hours),
        lastAt: ago(27 * hours),
        method: 'PATCH',
        path: path(`Groups/${exampleId('a0c0b600', 18)}`),
        status: 400,
        scimType: 'invalidValue',
        detail: 'A member is not a user of this directory.',
      },
    ],
    managesEveryAdministrator: true,
    handovers: [offered],
  };
}

export const provisioningRoutes = (): ExampleRoute[] => [
  get<BrowserScimProvisioningData, BrowserScimProvisioningResponses>(
    '/web-api/settings/sign-in/{connectionId}/provisioning',
    ({ path }) => {
      if (!connectionIds.includes(path.connectionId)) throw new Error('This connection does not exist in the example workspace.');
      return { directory: path.connectionId === okta ? directory() : null };
    },
  ),
];
