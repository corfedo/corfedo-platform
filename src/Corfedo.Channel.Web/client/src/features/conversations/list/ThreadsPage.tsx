import { useEffect, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link, useNavigate, useSearch } from '@tanstack/react-router';
import { EllipsisIcon, PlusIcon, RotateCcwIcon } from 'lucide-react';
import type { BrowserConversationSummary } from '../../../api/generated';
import { BrowserError } from '../../../api/http';
import { useSecurityScope } from '../../../app/context';
import { PageTitle } from '../../../components/Primitives';
import { DataTable, RowLink, type Column } from '../../../components/corfedo/DataTable';
import { FilterBar, type ActiveFilter } from '../../../components/corfedo/FilterBar';
import { Pager, useCursorTrail } from '../../../components/corfedo/Pager';
import { ago, formatDateTime } from '../../../lib/time';
import { QueryState } from '../../security/parts';
import { listQuery } from '../data/queries';
import { sources, type ThreadSource, type ThreadsSearch } from '../url';
import { ConversationMenu } from './ConversationMenu';
import { RunningDot, runningRefresh } from './RunningDot';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';

const sourceLabels: Record<Exclude<ThreadSource, 'all'>, string> = { web: 'Web', slack: 'Slack', teams: 'Teams', api: 'API' };

/**
 * The actor's threads by last activity, filtered by source (Web unless chosen; the default shows as a token until it is removed) and title,
 * paged by cursor, each with a menu to rename or delete it.
 */
export function ThreadsPage() {
  const scope = useSecurityScope();
  const search = useSearch({ from: '/workspace/threads' }) as ThreadsSearch;
  const navigate = useNavigate({ from: '/threads' });
  const onSearch = (next: ThreadsSearch, replace = false) => void navigate({ search: (previous) => ({ ...previous, ...next }), replace });
  const result = useQuery({
    ...listQuery(scope, search.source, search.q, search.cursor),
    placeholderData: (previous) => previous,
    refetchInterval: (query) => (query.state.data?.conversations.some((item) => item.running) ? runningRefresh : false),
  });
  const pager = useCursorTrail(search.cursor, { source: search.source, q: search.q }, (cursor) => onSearch({ cursor }));

  // A cursor the server no longer accepts (an old link) restarts from the first page.
  const [restarted, setRestarted] = useState(false);
  const rejected = result.isError && search.cursor !== undefined && result.error instanceof BrowserError && result.error.status === 400;
  useEffect(() => {
    if (rejected) {
      setRestarted(true);
      onSearch({ cursor: undefined }, true);
    }
  }, [rejected]);

  const rows = result.data?.conversations;
  const source = search.source ?? 'web';
  const sourceTokens: ActiveFilter[] = source === 'all' ? [] : [{ key: 'source', value: source }];
  const applyFilters = (next: ActiveFilter[]) => {
    setRestarted(false);
    onSearch({ source: (next.find((item) => item.key === 'source')?.value as ThreadSource | undefined) ?? 'all', cursor: undefined });
  };
  const columns: Column<BrowserConversationSummary>[] = [
    {
      header: 'Title',
      primary: true,
      cell: (row) => (
        <span className="flex min-w-0 items-center gap-2">
          <RowLink to="/threads/$threadId" params={{ threadId: row.conversationId }} className="min-w-0 truncate">
            {row.title}
          </RowLink>
          {row.source !== 'Web' && (
            <Badge variant="outline" className="shrink-0">
              {row.source === 'Api' ? 'API' : row.source}
            </Badge>
          )}
          {row.running && <RunningDot />}
        </span>
      ),
    },
    {
      header: 'Last activity',
      type: 'date',
      cell: (row) => (
        <time dateTime={row.lastActivityAt} title={formatDateTime(row.lastActivityAt)}>
          {ago(row.lastActivityAt)}
        </time>
      ),
    },
    {
      header: 'Actions',
      type: 'actions',
      cell: (row) => (
        <ConversationMenu conversation={row}>
          <Button variant="ghost" size="icon-sm" aria-label={`Actions for ${row.title}`}>
            <EllipsisIcon />
          </Button>
        </ConversationMenu>
      ),
    },
  ];
  const newConversation = (
    <Button asChild variant="outline">
      <Link to="/">
        <PlusIcon />
        New conversation
      </Link>
    </Button>
  );
  return (
    <div className="mx-auto w-full max-w-5xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6">
      <PageTitle title="Conversations" actions={newConversation}>
        Your conversations, most recently active first. Only you can see them.
      </PageTitle>
      {restarted && (
        <p role="status" className="mb-3 flex items-center gap-2 text-muted-foreground">
          <RotateCcwIcon className="size-4 shrink-0" aria-hidden="true" />
          This link pointed to a page that no longer exists. Showing the first page.
        </p>
      )}
      <DataTable
        caption="Conversations"
        columns={columns}
        rows={rows}
        rowKey={(row) => row.conversationId}
        pending={<QueryState query={result} loading="Loading conversations…" />}
        empty={
          search.q ? (
            <>
              No conversations match this filter.{' '}
              <button type="button" className="font-medium link" onClick={() => onSearch({ q: undefined, cursor: undefined })}>
                Clear filter
              </button>
            </>
          ) : source === 'slack' ? (
            'No conversations from Slack.'
          ) : source === 'teams' ? (
            'No conversations from Teams.'
          ) : source === 'api' ? (
            'No conversations from the API.'
          ) : (
            'No conversations yet.'
          )
        }
        toolbar={
          <FilterBar
            label="Filter conversations"
            definitions={[
              {
                key: 'source',
                label: 'Source',
                options: sources.filter((value) => value !== 'all').map((value) => ({ value, label: sourceLabels[value] })),
              },
            ]}
            filters={sourceTokens}
            onFiltersChange={applyFilters}
            placeholder="Filter by title"
            text={search.q}
            onText={(q) => {
              setRestarted(false);
              onSearch({ q, cursor: undefined });
            }}
          />
        }
        footer={
          rows && (
            <Pager
              next={result.data?.nextCursor ? () => pager.next(result.data!.nextCursor!) : undefined}
              previous={pager.previous}
              first={pager.first}
            />
          )
        }
      />
    </div>
  );
}
