import { queryOptions } from '@tanstack/react-query';
import {
  browserAiActorLimit,
  browserAiActorLimits,
  browserAiLimits,
  browserAiProviders,
  browserManagedAiProfiles,
} from '../../api/generated';
import { responseData } from '../../api/http';
import type { SecurityScope } from '../../app/security';
import { conversationKeys } from '../conversations/data/queries';

export const aiSettingsKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'ai-settings'] as const,
  providers: (scope: SecurityScope) => [...aiSettingsKeys.all(scope), 'providers'] as const,
  profiles: (scope: SecurityScope) => [...aiSettingsKeys.all(scope), 'profiles'] as const,
  limits: (scope: SecurityScope) => [...aiSettingsKeys.all(scope), 'limits'] as const,
  overrides: (scope: SecurityScope) => [...aiSettingsKeys.all(scope), 'overrides'] as const,
};

export const providersQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: aiSettingsKeys.providers(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserAiProviders({ client: scope.client, signal })), signal),
  });

export const managedProfilesQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: aiSettingsKeys.profiles(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserManagedAiProfiles({ client: scope.client, signal })), signal),
  });

export const limitsQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: aiSettingsKeys.limits(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserAiLimits({ client: scope.client, signal })), signal),
  });

/** One page of the members with their own limit. */
export const overridesQuery = (scope: SecurityScope, after?: string) =>
  queryOptions({
    queryKey: [...aiSettingsKeys.overrides(scope), after],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserAiActorLimits({ client: scope.client, signal, query: { cursor: after, limit: 50 } })),
        signal,
      ),
  });

/** One member's own monthly limit, if one is set. */
export const actorLimitQuery = (scope: SecurityScope, actorId: string) =>
  queryOptions({
    queryKey: [...aiSettingsKeys.overrides(scope), 'actor', actorId] as const,
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserAiActorLimit({ client: scope.client, signal, path: { actorId } })), signal),
  });

/** Reloads the AI settings and the profiles members choose from, which follow every change. */
export function refreshAiSettings(scope: SecurityScope) {
  if (scope.signal.aborted) return;
  void scope.queries.invalidateQueries({ queryKey: aiSettingsKeys.all(scope) });
  void scope.queries.invalidateQueries({ queryKey: conversationKeys.profiles(scope) });
}
