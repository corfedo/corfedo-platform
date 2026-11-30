import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useSecurityScope } from '../../../app/context';
import { historyQuery, searchKeys } from '../data/queries';
import { searchSource } from '../data/source';
import type { HistoryEntry } from '../model';

/**
 * The actor's recent searches in this workspace, with Remove and Clear history. An
 * entry this browser inserted has no backend ID until the list reloads; removing it reloads the list first.
 */
export function useSearchHistory(enabled = true) {
  const scope = useSecurityScope();
  const client = useQueryClient();
  const history = useQuery({ ...historyQuery(scope), enabled });
  const same = (left: HistoryEntry, right: HistoryEntry) => left.query === right.query;
  const remove = useMutation({
    mutationFn: async (entry: HistoryEntry) => {
      const id = entry.id.startsWith('pending:')
        ? (await client.fetchQuery({ ...historyQuery(scope), staleTime: 0 })).find((item) => same(item, entry))?.id
        : entry.id;
      if (id) await searchSource.removeHistory(scope, id);
    },
    onSuccess: (_, entry) =>
      client.setQueryData(searchKeys.history(scope), (entries: HistoryEntry[] | undefined) =>
        entries?.filter((item) => !same(item, entry)),
      ),
  });
  const clear = useMutation({
    mutationFn: () => searchSource.clearHistory(scope),
    onSuccess: () => client.setQueryData(searchKeys.history(scope), []),
  });
  return { entries: history.data ?? [], failed: history.isError || remove.isError || clear.isError, remove, clear };
}

/** Entries whose query holds every finished word of `text` (not the one still being typed), case-insensitively. */
export function matchingEntries(entries: HistoryEntry[], text: string, limit: number) {
  const words = text.toLowerCase().split(/\s+/);
  words.pop();
  return entries.filter((entry) => words.every((word) => entry.query.toLowerCase().includes(word))).slice(0, limit);
}
