import type { BrowserScimProblem, BrowserSignInTemplate } from '../../api/generated';
import { ago, formatDate, formatDateTime } from '../../lib/time';
import { providerOf } from '../access/managed';

/** What a problem means and what to change in the identity provider, from its cause and whether it names a user or a group. */
export function problemText(problem: Pick<BrowserScimProblem, 'cause' | 'resourceKind'>, preset: BrowserSignInTemplate) {
  const provider = providerOf({ preset });
  const group = problem.resourceKind === 'Group';
  const mappings = `Check the attribute mappings in ${provider}.`;
  switch (problem.cause) {
    case 'Malformed':
      return { title: 'Corfedo could not read a request.', hint: mappings };
    case 'TooLarge':
      return {
        title: 'A request was too large.',
        hint: group ? `Corfedo reads about 12,000 group members in one request. Split the group in ${provider}.` : mappings,
      };
    case 'InvalidValue':
      return { title: `Corfedo cannot store a value of this ${group ? 'group' : 'user'}.`, hint: mappings };
    case 'IdentityKeyMissing':
      return {
        title: 'This user has no identity key.',
        hint:
          preset === 'EntraId'
            ? 'Map the object ID to externalId in the attribute mappings of Microsoft Entra ID.'
            : `Map the user's ID to externalId in ${provider}.`,
      };
    case 'IdentityKeyChanged':
      return {
        title: 'This user now describes another person.',
        hint: `Remove the user from the application in ${provider} and assign the person again.`,
      };
    case 'UserNameTaken':
      return {
        title: 'Another user already has this username.',
        hint: `Two people in ${provider} have the same username. Change one of them.`,
      };
    case 'ExternalIdTaken':
      return {
        title: 'Another user already describes this person.',
        hint: `${capitalized(provider)} has two users for one person. Remove one of them.`,
      };
    case 'ServiceAccount':
      return group
        ? { title: 'A member of this group is a Corfedo service account.', hint: `Remove it from the group in ${provider}.` }
        : { title: 'This identity belongs to a Corfedo service account.', hint: `Remove it from the application in ${provider}.` };
    case 'ProvisionedElsewhere':
      return group
        ? { title: 'A member of this group is provisioned by another directory.', hint: 'Remove the person from one of the directories.' }
        : {
            title: 'Another directory already provisions this person.',
            hint: 'Remove the person from the other directory. Corfedo then adds them from here.',
          };
    case 'NotFound':
      return group
        ? { title: 'Corfedo has no such group.', hint: `Push the group again from ${provider}.` }
        : { title: 'Corfedo has no such user.', hint: `Remove the person from the application in ${provider} and assign them again.` };
    case 'UnknownMember':
      return {
        title: 'A member of this group is not a user of this directory.',
        hint: `Assign the person to the application in ${provider}, or remove them from the group.`,
      };
    case 'ObjectIdMismatch':
      return {
        title: 'This group does not match the group offered to the directory.',
        hint: 'Withdraw the offer, or push the group with the offered object ID.',
      };
    case 'GroupNameTaken':
      return {
        title: 'Another group already has this name.',
        hint: `Rename the group in ${provider}, or offer the Corfedo group to the directory.`,
      };
  }
}

/** How often and when the problem happened: "Once. Nov 13, 12:18 PM." or "14 times. Last 12 min. ago. First Nov 13, 2026." */
export function occurrences(problem: Pick<BrowserScimProblem, 'count' | 'firstAt' | 'lastAt'>, now = Date.now()) {
  const count = Number(problem.count);
  const last = ago(problem.lastAt, now);
  return count === 1
    ? `Once. ${formatDateTime(problem.lastAt)}.`
    : `${count.toLocaleString('en-US')} times. Last ${last === 'now' ? 'just now' : last}. First ${formatDate(problem.firstAt)}.`;
}

/** The last failed request as a line: its method and the path under the directory's address, or the application of a staged user. */
export function lastRequest(problem: Pick<BrowserScimProblem, 'method' | 'path'>, directoryUrl: string) {
  if (problem.method === 'APPLY') return 'Applying the staged user';
  const base = new URL(directoryUrl).pathname;
  return `${problem.method} ${problem.path.startsWith(base) ? problem.path.slice(base.length) : problem.path}`;
}

const capitalized = (text: string) => text.charAt(0).toUpperCase() + text.slice(1);
