import { infiniteQueryOptions, queryOptions } from '@tanstack/react-query';
import {
  browserCompleteCode,
  browserDependencyMatches,
  browserDependencyProjects,
  browserDependencyTree,
  browserDependencyUse,
  browserIndexBuilds,
  browserIndexConfiguration,
  browserListCodeTree,
  browserListFileSymbols,
  browserLookupSymbols,
  browserReadFile,
  browserRepository,
  browserRepositoryAccess,
  browserRepositoryLookup,
  browserRepositoryReadme,
  browserRepositoryConnections,
  browserRepositoryDirectory,
  browserRepositoryDependencies,
  browserRepositoryDirectorySummary,
  browserRepositorySecurityCoverage,
  type BrowserDependencyDirectness,
  type BrowserDependencyProjectKind,
  type BrowserDependencyTreeGroup,
  type BrowserPackageOrigin,
  type BrowserDependencyEcosystem,
  type BrowserRepositoryDirectorySort,
  type BrowserRepositoryStatus,
} from '../../../api/generated';
import { responseData } from '../../../api/http';
import type { SecurityScope } from '../../../app/security';

export const repositoryKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'repositories'] as const,
  directory: (scope: SecurityScope, filter: DirectoryQuery) => [...repositoryKeys.all(scope), 'directory', filter] as const,
  summary: (scope: SecurityScope) => [...repositoryKeys.all(scope), 'summary'] as const,
  repository: (scope: SecurityScope, repositoryId: string) => [...repositoryKeys.all(scope), 'repository', repositoryId] as const,
};

export type DirectoryQuery = {
  q?: string;
  source?: string;
  status?: BrowserRepositoryStatus;
  sort?: BrowserRepositoryDirectorySort;
  gone?: boolean;
  cursor?: string;
};
export const directoryQuery = (scope: SecurityScope, filter: DirectoryQuery) =>
  queryOptions({
    queryKey: repositoryKeys.directory(scope, filter),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserRepositoryDirectory({ client: scope.client, signal, query: filter })), signal),
  });

/** The number of repositories the actor can identify, per status, and how many are no longer found on their forge. */
export const summaryQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: repositoryKeys.summary(scope),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserRepositoryDirectorySummary({ client: scope.client, signal })), signal),
  });

export const repositoryQuery = (scope: SecurityScope, repositoryId: string) =>
  queryOptions({
    queryKey: repositoryKeys.repository(scope, repositoryId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserRepository({ client: scope.client, signal, path: { repositoryId } })), signal),
  });

/**
 * The repository a readable address names, or the candidates of a name several repositories share. A unique match is the repository read
 * itself, so it fills `repositoryQuery` and the page reads the repository once.
 */
export const repositoryLookupQuery = (scope: SecurityScope, name: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.all(scope), 'lookup', name],
    queryFn: async ({ signal, client }) => {
      const lookup = await scope.run(
        (signal) => responseData(browserRepositoryLookup({ client: scope.client, signal, query: { name } })),
        signal,
      );
      if (lookup.repository) client.setQueryData(repositoryQuery(scope, lookup.repository.repositoryId).queryKey, lookup.repository);
      return lookup;
    },
  });

/** Who has access to the repository. */
export const repositoryAccessQuery = (scope: SecurityScope, repositoryId: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'access'],
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserRepositoryAccess({ client: scope.client, signal, path: { repositoryId } })), signal),
  });

/** A page of the repository's dependencies, one row per package, version and kind of use; `package` is a canonical name and needs its ecosystem. */
export type DependenciesQuery = {
  q?: string;
  ecosystem?: BrowserDependencyEcosystem;
  package?: string;
  version?: string;
  directness?: BrowserDependencyDirectness;
  vulnerable?: boolean;
  cursor?: string;
  limit?: number;
};
export const dependenciesQuery = (scope: SecurityScope, repositoryId: string, filter: DependenciesQuery) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'dependencies', filter],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserRepositoryDependencies({ client: scope.client, signal, path: { repositoryId }, query: filter })),
        signal,
      ),
  });

/** The repository's dependency projects in its serving build in pages of 200; the revision names that build to the tree, match and use reads. */
export const projectsQuery = (scope: SecurityScope, repositoryId: string) =>
  infiniteQueryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'dependency-projects'],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ signal, pageParam }) =>
      scope.run(
        (signal) =>
          responseData(browserDependencyProjects({ client: scope.client, signal, path: { repositoryId }, query: { cursor: pageParam } })),
        signal,
      ),
    getNextPageParam: (page) => page.nextCursor ?? undefined,
  });

/**
 * One level of a project's tree in pages of 500: an instance's requirements (with the instances above it, which mark cycles), one
 * group of the instances no direct package reaches, or the project's top level.
 */
export type TreeLevel = {
  revision: string;
  project: BrowserDependencyProjectKind;
  path?: string;
  parent?: number;
  ancestors?: number[];
  group?: BrowserDependencyTreeGroup;
};
export const treeLevelQuery = (scope: SecurityScope, repositoryId: string, level: TreeLevel) =>
  infiniteQueryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'dependency-tree', level],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ signal, pageParam }) =>
      scope.run(
        (signal) =>
          responseData(
            browserDependencyTree({
              client: scope.client,
              signal,
              path: { repositoryId },
              query: {
                revision: level.revision,
                project: level.project,
                path: level.path,
                parent: level.parent,
                ancestor: level.ancestors,
                group: level.group,
                cursor: pageParam,
                limit: 500,
              },
            }),
          ),
        signal,
      ),
    getNextPageParam: (page) => page.nextCursor ?? undefined,
    staleTime: Infinity,
  });

/** The rows matching the tab's filters with the path above each, or every package's shortest place without filters. */
export type MatchFilter = { q?: string; ecosystem?: BrowserDependencyEcosystem; vulnerable?: boolean };
export const matchesQuery = (scope: SecurityScope, repositoryId: string, revision: string, filter: MatchFilter) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'dependency-matches', revision, filter],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserDependencyMatches({
              client: scope.client,
              signal,
              path: { repositoryId },
              query: { revision, ...filter, vulnerable: filter.vulnerable || undefined },
            }),
          ),
        signal,
      ),
    staleTime: Infinity,
  });

/** One use of a package for its preview: its row, project, chains, neighbours and declarations. */
export type UseQuery = {
  path: string;
  ecosystem: BrowserDependencyEcosystem;
  name: string;
  origin: BrowserPackageOrigin;
  text: string;
  location?: string;
  ordinal?: number;
  revision?: string;
};
export const dependencyUseQuery = (scope: SecurityScope, repositoryId: string, use: UseQuery) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'dependency-use', use],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserDependencyUse({ client: scope.client, signal, path: { repositoryId }, query: use })),
        signal,
      ),
  });

/** The number of builds a repository overview lists. */
export const overviewBuilds = 5;

/** One page of the repository's builds, newest first; `limit` defaults to the read's page size. */
export const buildsQuery = (scope: SecurityScope, repositoryId: string, cursor?: string, limit?: number) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'builds', cursor ?? null, limit ?? null],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserIndexBuilds({ client: scope.client, signal, path: { repositoryId }, query: { cursor, limit } })),
        signal,
      ),
  });

/** The ref and settings builds of the repository use. */
export const indexConfigurationQuery = (scope: SecurityScope, repositoryId: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'index-configuration'],
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserIndexConfiguration({ client: scope.client, signal, path: { repositoryId } })), signal),
  });

/** The forge connections linked to the repository. */
export const repositoryConnectionsQuery = (scope: SecurityScope, repositoryId: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'connections'],
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserRepositoryConnections({ client: scope.client, signal, path: { repositoryId } })), signal),
  });

/** One page of a directory at a revision; the root without a directory. Reads at a pinned commit do not change, so they stay fresh. */
export const treeQuery = (scope: SecurityScope, repositoryId: string, revision: string, directory = '', continuation?: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'tree', revision, directory, continuation ?? null],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserListCodeTree({
              client: scope.client,
              signal,
              query: { repositoryId, revision, directory: directory || undefined, continuation },
            }),
          ),
        signal,
      ),
    staleTime: Infinity,
  });

/**
 * A directory at a revision, or at the published build without one, page by page; each page scans the whole build, so pages are as
 * large as the read allows.
 */
export const treePagesQuery = (scope: SecurityScope, repositoryId: string, revision: string | undefined, directory: string) =>
  infiniteQueryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'tree-pages', revision ?? null, directory],
    queryFn: ({ signal, pageParam }) =>
      scope.run(
        (signal) =>
          responseData(
            browserListCodeTree({
              client: scope.client,
              signal,
              query: {
                repositoryId,
                revision: revision || undefined,
                directory: directory || undefined,
                continuation: pageParam,
                pageSize: 1000,
              },
            }),
          ),
        signal,
      ),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (page) => (page.status === 'Found' ? (page.continuation ?? undefined) : undefined),
    staleTime: Infinity,
  });

/** The README of the published build at `revision`, the published commit; a new build reads it again. */
export const readmeQuery = (scope: SecurityScope, repositoryId: string, revision: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'readme', revision],
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserRepositoryReadme({ client: scope.client, signal, path: { repositoryId } })), signal),
    staleTime: Infinity,
  });

/** A whole file at a pinned commit. */
export const fileQuery = (scope: SecurityScope, repositoryId: string, revision: string, path: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'file', revision, path],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserReadFile({ client: scope.client, signal, query: { repositoryId, revision, path } })),
        signal,
      ),
    staleTime: Infinity,
  });

export const securityCoverageQuery = (scope: SecurityScope, repositoryId: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'security-coverage'],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserRepositorySecurityCoverage({ client: scope.client, signal, path: { repositoryId } })),
        signal,
      ),
  });

/** The symbols defined in a file at a pinned commit (the read's maximum page). */
export const fileSymbolsQuery = (scope: SecurityScope, repositoryId: string, revision: string, path: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'symbols', revision, path],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(browserListFileSymbols({ client: scope.client, signal, query: { repositoryId, revision, path, pageSize: 1000 } })),
        signal,
      ),
    staleTime: Infinity,
  });

/** Definitions named exactly `name` in the repository's published build. */
export const symbolLookupQuery = (scope: SecurityScope, repositoryId: string, name: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'lookup', name],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserLookupSymbols({ client: scope.client, signal, query: { repositoryId, name, limit: 50 } })),
        signal,
      ),
  });

/**
 * Paths of files in the repository's published build: those whose file name starts with `prefix`, or, when `prefix` contains a
 * slash, whose path from the root does.
 */
export const fileCompletionsQuery = (scope: SecurityScope, repositoryId: string, prefix: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'file-completions', prefix],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserCompleteCode({
              client: scope.client,
              signal,
              query: { field: prefix.includes('/') ? 'Path' : 'Filename', prefix, repositoryId, limit: 50 },
            }),
          ),
        signal,
      ),
    staleTime: 60_000,
  });

/** Names of symbols defined in the repository's published build that start with `prefix`. */
export const symbolCompletionsQuery = (scope: SecurityScope, repositoryId: string, prefix: string) =>
  queryOptions({
    queryKey: [...repositoryKeys.repository(scope, repositoryId), 'symbol-completions', prefix],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(browserCompleteCode({ client: scope.client, signal, query: { field: 'Symbol', prefix, repositoryId, limit: 20 } })),
        signal,
      ),
    staleTime: 60_000,
  });
