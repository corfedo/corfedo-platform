import type { BrowserAccessSource, BrowserGroupRepositoryRole, BrowserGroupTenantRole } from '../../api/generated';

/*
 * The access vocabulary: workspace roles, workspace permissions and repository access,
 * from the permission model's membership roles, tenant roles and repository roles.
 */

/** Repository roles in the order they are offered, from least to most access. */
export const repositoryRoles: BrowserGroupRepositoryRole[] = ['SecurityReader', 'Reader', 'Triage', 'Maintainer', 'Admin'];
export const repositoryRoleLabels: Record<BrowserGroupRepositoryRole, string> = {
  SecurityReader: 'Security reader',
  Reader: 'Reader',
  Triage: 'Triage',
  Maintainer: 'Maintainer',
  Admin: 'Admin',
};
export const repositoryRoleHints: Record<BrowserGroupRepositoryRole, string> = {
  SecurityReader: 'Dependencies and security findings, without code.',
  Reader: 'Code, dependencies, security findings and indexing status.',
  Triage: 'Reader, and dismisses and reopens findings.',
  Maintainer: 'Triage, and changes indexing and sees who has access.',
  Admin: 'Every repository permission, including changing access.',
};

/** What each repository role allows, as the rows of the role comparison. */
export const repositoryCapabilities: { label: string; roles: BrowserGroupRepositoryRole[] }[] = [
  { label: 'See the repository', roles: ['SecurityReader', 'Reader', 'Triage', 'Maintainer', 'Admin'] },
  { label: 'Search and read code', roles: ['Reader', 'Triage', 'Maintainer', 'Admin'] },
  { label: 'Dependencies and security findings', roles: ['SecurityReader', 'Reader', 'Triage', 'Maintainer', 'Admin'] },
  { label: 'Dismiss and reopen findings', roles: ['Triage', 'Maintainer', 'Admin'] },
  { label: 'Indexing status and history', roles: ['Reader', 'Triage', 'Maintainer', 'Admin'] },
  { label: 'Change indexing and reindex', roles: ['Maintainer', 'Admin'] },
  { label: 'See who has access', roles: ['Maintainer', 'Admin'] },
  { label: 'Change access and delete the repository', roles: ['Admin'] },
];

/** Workspace permissions that administer parts of the workspace, in the order they are offered. */
export const administrationRoles: BrowserGroupTenantRole[] = [
  'AccessManager',
  'RepositoryAdministrator',
  'AiAdministrator',
  'AuditReader',
  'IntegrationAdministrator',
];
/** Workspace permissions that give a role on every repository. */
export const everyRepositoryRoles: BrowserGroupTenantRole[] = ['RepositoryReader', 'SecurityManager'];
export const tenantRoles: BrowserGroupTenantRole[] = [...administrationRoles, ...everyRepositoryRoles];

export const tenantRoleLabels: Record<BrowserGroupTenantRole, string> = {
  AccessManager: 'Access manager',
  RepositoryAdministrator: 'Repository administrator',
  RepositoryReader: 'Repository reader',
  SecurityManager: 'Security manager',
  AiAdministrator: 'AI administrator',
  AuditReader: 'Audit reader',
  IntegrationAdministrator: 'Integration administrator',
};
export const tenantRoleHints: Record<BrowserGroupTenantRole, string> = {
  AccessManager: 'Members, groups, service accounts and client access, and reading sign-in settings.',
  RepositoryAdministrator: 'Sources and repositories, and Admin on every repository.',
  RepositoryReader: 'Reader on every repository.',
  SecurityManager: 'Dependencies and security findings on every repository, with triage and without code.',
  AiAdministrator:
    'AI providers, profiles and spending limits, every profile, every run as far as the workspace allows, and reading the names of members and groups.',
  AuditReader: 'The audit log and the names of members and groups.',
  IntegrationAdministrator: 'Integrations such as Slack, with their access, profile and channels.',
};

/** The repository role a workspace permission gives on every repository, for the "All repositories" rows. */
export const everyRepositoryRole: Partial<Record<BrowserGroupTenantRole, string>> = {
  RepositoryAdministrator: 'Admin',
  RepositoryReader: 'Reader',
  SecurityManager: 'Security reader with triage',
};

/** Splits workspace permissions into administration and access to every repository, keeping the offered order. */
export function permissionParts<T extends { role: BrowserGroupTenantRole }>(held: T[]) {
  const order = (role: BrowserGroupTenantRole) => tenantRoles.indexOf(role);
  const sorted = [...held].sort((a, b) => order(a.role) - order(b.role));
  return {
    administration: sorted.filter((x) => administrationRoles.includes(x.role)),
    everyRepository: sorted.filter((x) => everyRepositoryRoles.includes(x.role)),
  };
}

/** The role a source gives, for "All repositories · Reader" and table cells. */
export function sourceRole(source: BrowserAccessSource) {
  if (source.repositoryRole) return repositoryRoleLabels[source.repositoryRole];
  return source.tenantRole ? (everyRepositoryRole[source.tenantRole] ?? tenantRoleLabels[source.tenantRole]) : '';
}

/** Where a source comes from, as a short phrase: "Direct", "Through Engineering", "Workspace administrator". */
export function sourceOrigin(source: BrowserAccessSource) {
  const group = source.group?.name ?? 'an unnamed group';
  switch (source.kind) {
    case 'Administrator':
      return 'Workspace administrator';
    case 'BaseRole':
      return 'Default repository role';
    case 'Direct':
      return 'Direct';
    case 'Group':
      return `Through ${group}`;
    case 'TenantRole':
      return tenantRoleLabels[source.tenantRole!];
    case 'GroupTenantRole':
      return `${tenantRoleLabels[source.tenantRole!]} through ${group}`;
  }
}

/** One source as a sentence fragment: "Through Engineering · Maintainer". */
export const sourceText = (source: BrowserAccessSource) => `${sourceOrigin(source)} · ${sourceRole(source)}`;

/**
 * What remains after removing one direct role, because access is additive: the other sources on the repository, or none.
 * `sources` are every source of the member's access to that repository.
 */
export function remainingAccess(name: string, removed: BrowserGroupRepositoryRole, sources: BrowserAccessSource[]) {
  const rest = sources.filter((source) => !(source.kind === 'Direct' && source.repositoryRole === removed));
  const head = `Removes the direct ${repositoryRoleLabels[removed]} role.`;
  if (rest.length === 0) return `${head} ${name} will have no access to this repository.`;
  const kept = rest.map(keptText);
  return `${head} ${name} keeps ${list(kept)}.`;
}

function keptText(source: BrowserAccessSource) {
  const role = sourceRole(source);
  const group = source.group?.name ?? 'an unnamed group';
  switch (source.kind) {
    case 'Administrator':
      return `${role} as a workspace administrator`;
    case 'BaseRole':
      return `${role} from the default repository role`;
    case 'Direct':
      return `${role} directly`;
    case 'Group':
      return `${role} through ${group}`;
    case 'TenantRole':
      return `${role} as ${tenantRoleLabels[source.tenantRole!]}`;
    case 'GroupTenantRole':
      return `${role} as ${tenantRoleLabels[source.tenantRole!]} through ${group}`;
  }
}

/** Joins phrases as "a, b and c". */
export function list(items: string[]) {
  return items.length <= 1 ? items.join('') : `${items.slice(0, -1).join(', ')} and ${items[items.length - 1]}`;
}
