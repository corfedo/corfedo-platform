import type { ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { PlusIcon } from 'lucide-react';
import type { BrowserContextSummary } from '../../api/generated';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { useHandoff } from '../../app/handoff';
import { PageTitle, Section } from '../../components/Primitives';
import { DataTable, RowLink } from '../../components/corfedo/DataTable';
import { QueryState } from '../security/parts';
import { formatDate } from '../../lib/time';
import { counted } from '../groups/GroupPage';
import { contextsQuery } from './queries';
import { Button } from '@/components/ui/button';

type Base = '/account/contexts' | '/settings/contexts';

/** `/account/contexts`: the caller's contexts with Create, then the workspace contexts, which every member can use. */
export function AccountContextsPage() {
  const scope = useSecurityScope();
  const query = useQuery(contextsQuery(scope));
  const manager = offered(useWriteAction('WorkspaceContextsWrite'));
  const deleted = useHandoff('contextDeleted');
  const contexts = query.data?.contexts;
  const create = (
    <Button asChild>
      <Link to="/account/contexts/new">
        <PlusIcon aria-hidden="true" />
        Create context
      </Link>
    </Button>
  );
  return (
    <>
      <PageTitle title="Your contexts" actions={create}>
        Named sets of repositories to search together and to give the agent as sources.
      </PageTitle>
      {deleted && (
        <p role="status" className="mb-4 text-muted-foreground">
          {deleted}
        </p>
      )}
      <Section title="Your contexts">
        <ContextTable
          base="/account/contexts"
          caption="Your contexts"
          rows={contexts?.filter((x) => x.owner === 'Personal')}
          pending={<QueryState query={query} loading="Loading contexts…" />}
          empty={
            <div className="grid justify-items-start gap-3">
              <p className="text-muted-foreground">Save a set of repositories to search them together.</p>
              {create}
            </div>
          }
        />
      </Section>
      <Section
        title="Workspace contexts"
        description="Every member can use these."
        actions={
          manager && (
            <Button asChild variant="outline" size="sm">
              <Link to="/settings/contexts">Manage</Link>
            </Button>
          )
        }
      >
        <ContextTable
          base="/account/contexts"
          caption="Workspace contexts"
          rows={contexts?.filter((x) => x.owner === 'Workspace')}
          pending={<QueryState query={query} loading="Loading contexts…" />}
          empty={<p className="text-muted-foreground">This workspace has no contexts.</p>}
        />
      </Section>
    </>
  );
}

/** `/settings/contexts`: the workspace contexts, which every member can use, with Create. */
export function WorkspaceContextsPage() {
  const scope = useSecurityScope();
  const query = useQuery(contextsQuery(scope));
  const deleted = useHandoff('contextDeleted');
  return (
    <>
      <PageTitle
        title="Contexts"
        actions={
          <Button asChild>
            <Link to="/settings/contexts/new">
              <PlusIcon aria-hidden="true" />
              Create context
            </Link>
          </Button>
        }
      >
        Named sets of repositories every member can search and give the agent as sources. Members see only the repositories they can read.
      </PageTitle>
      {deleted && (
        <p role="status" className="mb-4 text-muted-foreground">
          {deleted}
        </p>
      )}
      <ContextTable
        base="/settings/contexts"
        caption="Workspace contexts"
        rows={query.data?.contexts.filter((x) => x.owner === 'Workspace')}
        pending={<QueryState query={query} loading="Loading contexts…" />}
        empty={<p className="text-muted-foreground">This workspace has no contexts.</p>}
      />
    </>
  );
}

function ContextTable({
  base,
  caption,
  rows,
  pending,
  empty,
}: {
  base: Base;
  caption: string;
  rows: BrowserContextSummary[] | undefined;
  pending: ReactNode;
  empty: ReactNode;
}) {
  return (
    <DataTable
      caption={caption}
      rows={rows}
      rowKey={(context) => context.contextId}
      pending={pending}
      empty={empty}
      columns={[
        {
          header: 'Context',
          primary: true,
          wrap: true,
          cell: (context) => (
            <>
              <RowLink to={`${base}/$contextId`} params={{ contextId: context.contextId }} className="font-medium">
                {context.name}
              </RowLink>
              {context.description && <span className="block text-xs text-muted-foreground">{context.description}</span>}
            </>
          ),
        },
        { header: 'Repositories', type: 'number', cell: (context) => counted(context.repositoryCount, 'repository', 'repositories') },
        { header: 'Changed', type: 'date', cell: (context) => formatDate(context.changedAt) },
      ]}
    />
  );
}
