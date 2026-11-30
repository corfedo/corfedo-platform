import type { RepositoryDependency, SearchRepository } from './model';

/*
 * Repository names on the search page: the forge icon replaces the host, and a name is
 * qualified by its owner only when the names shown span several owners. The page's repository table supplies host, provider,
 * owner and name; a canonical name the table does not hold is split by its slashes.
 */

const providers: Record<string, string> = {
  'github.com': 'GitHub',
  'gitlab.com': 'GitLab',
  'bitbucket.org': 'BitbucketCloud',
  'codeberg.org': 'Forgejo',
};

/** A canonical name's parts: the host, the owner (namespace) and the name. */
export function nameParts(
  canonical: string,
  table?: ReadonlyMap<string, SearchRepository>,
): { host: string; owner: string; name: string; provider?: string } {
  const known = table?.get(canonical);
  if (known) return { host: known.host, owner: known.owner, name: known.name, provider: known.provider };
  const parts = canonical.split('/');
  if (parts.length < 3) return { host: '', owner: parts.length === 2 ? parts[0] : '', name: parts.at(-1)! };
  return { host: parts[0], owner: parts.slice(1, -1).join('/'), name: parts.at(-1)!, provider: providers[parts[0].toLowerCase()] };
}

/** The repository table by canonical name. */
export const repositoryTable = (repositories: SearchRepository[]) =>
  new Map(repositories.map((repository) => [repository.repository, repository]));

/** Whether the names span several owners, in which case each is shown as owner/name. */
export function severalOwners(names: Iterable<string>, table?: ReadonlyMap<string, SearchRepository>) {
  const owners = new Set<string>();
  for (const name of names) owners.add(nameParts(name, table).owner.toLowerCase());
  return owners.size > 1;
}

/** The name shown for a repository: `name`, or `owner/name` when several owners are shown. */
export function shortName(canonical: string, qualified: boolean, table?: ReadonlyMap<string, SearchRepository>) {
  const parts = nameParts(canonical, table);
  return qualified && parts.owner ? `${parts.owner}/${parts.name}` : parts.name;
}

const shownVersions = 3;

/** A `depends_on:` match on a repository row: "Npgsql 8.0.3", "Npgsql 8.0.3, 7.0.1, 6.0.0 +2" or "Npgsql declared ^8.0". */
export function dependencyText(dependency: RepositoryDependency) {
  const declared = dependency.installed.length === 0;
  const versions = declared ? dependency.declared : dependency.installed;
  const more = versions.length - shownVersions;
  const list = versions.slice(0, shownVersions).join(', ') + (more > 0 ? ` +${more}` : '');
  return `${dependency.package}${declared ? ' declared' : ''} ${list}`;
}
