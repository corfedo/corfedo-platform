import { useContext, useDeferredValue, useId, useState, type FormEvent } from 'react';
import { keepPreviousData, useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { SearchIcon, XIcon } from 'lucide-react';
import {
  browserChangeContext,
  browserCreateContext,
  browserDeleteContext,
  type BrowserContext,
  type BrowserContextOwner,
  type BrowserRepositoryStatus,
} from '../../api/generated';
import { nameFailure, responseData, revisionChanged } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { useHandoff } from '../../app/handoff';
import { Failure, Loading, PageTitle, Section, Status } from '../../components/Primitives';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { DataTable } from '../../components/corfedo/DataTable';
import { Field } from '../connect/ApiKeyForm';
import { counted } from '../groups/GroupPage';
import { ForgeIcon, StatusBadge } from '../repositories/parts';
import { maximumRepositories, ownerLabels, repositoryChanges } from './model';
import { ContextSearch } from './search';
import { contextQuery, refreshContexts, repositoriesQuery } from './queries';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Textarea } from '@/components/ui/textarea';

export type ContextBase = '/account/contexts' | '/settings/contexts';
type Repository = { repositoryId: string; name: string; provider: string; status?: BrowserRepositoryStatus };

const titles: Record<ContextBase, string> = { '/account/contexts': 'Your contexts', '/settings/contexts': 'Contexts' };
const trail = (base: ContextBase) => (
  <Link to={base} className="hover:underline">
    {titles[base]}
  </Link>
);
const staleNotice = 'Someone changed this context. Review it and save again.';

/** A new context of the page's owner: personal under the account, the workspace's under settings. */
export function NewContextPage({ base }: { base: ContextBase }) {
  return <ContextForm base={base} owner={base === '/account/contexts' ? 'Personal' : 'Workspace'} />;
}

/** A context: its form when the caller may manage it, otherwise the repositories it can read in it. */
export function ContextPage({ base, contextId }: { base: ContextBase; contextId: string }) {
  const scope = useSecurityScope();
  const query = useQuery(contextQuery(scope, contextId));
  // A stale save reloads the context; the notice outlives the form, which starts again from the reloaded revision.
  const [stale, setStale] = useState(false);
  // Taken here, not in the form: the new-context form is still shown when its save arrives here.
  const saved = useHandoff('contextSaved');
  if (query.isPending)
    return (
      <>
        <PageTitle title="Context" trail={trail(base)} />
        <Loading>Loading context…</Loading>
      </>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title="Context" trail={trail(base)} />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  const entry = query.data;
  if (!entry.context.manageable) return <ReadOnly base={base} entry={entry} />;
  // A new revision starts the form again from the stored context.
  return (
    <ContextForm
      key={entry.context.revision}
      base={base}
      owner={entry.context.owner}
      entry={entry}
      saved={saved}
      stale={stale}
      onStale={setStale}
    />
  );
}

function ReadOnly({ base, entry }: { base: ContextBase; entry: BrowserContext }) {
  const { context } = entry;
  return (
    <>
      <PageTitle
        title={context.name}
        page={`${context.name} · ${titles[base]}`}
        trail={trail(base)}
        badges={<Badge variant="outline">{ownerLabels[context.owner]}</Badge>}
        actions={<SearchInContext entry={entry} />}
      >
        {context.description || undefined}
      </PageTitle>
      <Repositories rows={entry.repositories.map((x) => ({ ...x }))} />
    </>
  );
}

function SearchInContext({ entry }: { entry: BrowserContext }) {
  const query = useContext(ContextSearch);
  return (
    <Button asChild variant="outline">
      <Link to="/search" search={{ q: query(entry) }}>
        <SearchIcon aria-hidden="true" />
        Search in this context
      </Link>
    </Button>
  );
}

function ContextForm({
  base,
  owner,
  entry,
  saved,
  stale = false,
  onStale,
}: {
  base: ContextBase;
  owner: BrowserContextOwner;
  entry?: BrowserContext;
  saved?: string;
  stale?: boolean;
  onStale?: (stale: boolean) => void;
}) {
  const write = useWriteAction();
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const id = useId();
  const context = entry?.context;
  const initial =
    entry?.repositories.map((x) => ({ repositoryId: x.repositoryId, name: x.name, provider: x.provider, status: x.status })) ?? [];
  const [name, setName] = useState(context?.name ?? '');
  const [description, setDescription] = useState(context?.description ?? '');
  const [repositories, setRepositories] = useState<Repository[]>(initial);
  const [deleting, setDeleting] = useState(false);
  const changes = repositoryChanges(
    initial.map((x) => x.repositoryId),
    repositories.map((x) => x.repositoryId),
  );
  const dirty =
    !context ||
    name.trim() !== context.name ||
    description.trim() !== (context.description ?? '') ||
    changes.add.length + changes.remove.length > 0;

  const save = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        context
          ? responseData(
              browserChangeContext({
                client: scope.client,
                signal,
                headers: scope.headers,
                path: { contextId: context.contextId },
                body: {
                  revision: context.revision,
                  name: name.trim() !== context.name ? name.trim() : null,
                  description: description.trim() !== (context.description ?? '') ? description.trim() : null,
                  add: changes.add,
                  remove: changes.remove,
                },
              }),
            )
          : responseData(
              browserCreateContext({
                client: scope.client,
                signal,
                headers: scope.headers,
                body: {
                  name: name.trim(),
                  description: description.trim() || null,
                  owner,
                  repositoryIds: repositories.map((x) => x.repositoryId),
                },
              }),
            ),
      ),
    onSuccess: (result) => {
      refreshContexts(scope);
      void navigate({
        to: `${base}/$contextId`,
        params: { contextId: result.contextId },
        state: { contextSaved: context ? 'Saved.' : `Created “${result.name}”.` },
        replace: !!context,
      });
    },
    onError: (error) => {
      if (revisionChanged(error)) onStale?.(true);
    },
  });
  const removeInaccessible = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserChangeContext({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { contextId: context!.contextId },
            body: { revision: context!.revision, removeInaccessible: true },
          }),
        ),
      ),
    onSuccess: () => refreshContexts(scope),
    onError: (error) => {
      if (revisionChanged(error)) onStale?.(true);
    },
  });
  const remove = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserDeleteContext({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { contextId: context!.contextId },
            body: { revision: context!.revision },
          }),
        ),
      ),
    onSuccess: () => {
      refreshContexts(scope);
      void navigate({ to: base, state: { contextDeleted: `Deleted “${context!.name}”.` } });
    },
  });

  const submit = (event: FormEvent) => {
    event.preventDefault();
    if (name.trim() && dirty) {
      onStale?.(false);
      save.mutate();
    }
  };
  const failure = nameFailure(save.error);
  const title = context?.name ?? 'Create context';
  return (
    <>
      <PageTitle
        title={title}
        page={`${title} · ${titles[base]}`}
        trail={trail(base)}
        badges={context && <Badge variant="outline">{ownerLabels[context.owner]}</Badge>}
        actions={
          context && (
            <div className="flex gap-2">
              <SearchInContext entry={entry!} />
              <Button variant="outline" onClick={() => setDeleting(true)}>
                Delete
              </Button>
            </div>
          )
        }
      >
        {context
          ? undefined
          : owner === 'Personal'
            ? 'Only you can use this context.'
            : 'Every member can use this context. Members see only the repositories they can read.'}
      </PageTitle>
      {(stale || saved) && (
        <p role="status" className="mb-4 text-muted-foreground">
          {stale ? staleNotice : saved}
        </p>
      )}
      <form noValidate onSubmit={submit} className="grid gap-6">
        <div className="grid max-w-xl gap-4">
          <Field id={`${id}-name`} label="Name" error={failure.name}>
            <Input
              id={`${id}-name`}
              value={name}
              onChange={(event) => setName(event.target.value)}
              maxLength={200}
              autoComplete="off"
              aria-invalid={!!failure.name}
            />
          </Field>
          <Field id={`${id}-description`} label="Description (optional)">
            <Textarea
              id={`${id}-description`}
              value={description}
              onChange={(event) => setDescription(event.target.value)}
              maxLength={500}
              rows={2}
            />
          </Field>
        </div>
        <Section title="Repositories" className="mb-0" description={counted(repositories.length, 'repository', 'repositories')}>
          {!!context?.inaccessibleCount && (
            <p className="mb-3 flex flex-wrap items-center gap-x-3 gap-y-1">
              <span>{counted(context.inaccessibleCount, 'repository', 'repositories')} you can’t access</span>
              <WriteButton
                action={write}
                type="button"
                variant="outline"
                size="sm"
                disabled={removeInaccessible.isPending || dirty}
                onClick={() => removeInaccessible.mutate()}
              >
                {removeInaccessible.isPending ? 'Removing…' : 'Remove them'}
              </WriteButton>
            </p>
          )}
          {removeInaccessible.isError && !revisionChanged(removeInaccessible.error) && (
            <Failure error={removeInaccessible.error} title="The repositories were not removed" />
          )}
          <AddRepositories
            chosen={repositories}
            onAdd={(repository) => setRepositories((current) => [...current, repository].toSorted((a, b) => a.name.localeCompare(b.name)))}
          />
          <Repositories
            rows={repositories}
            onRemove={(repositoryId) => setRepositories((current) => current.filter((x) => x.repositoryId !== repositoryId))}
          />
        </Section>
        {failure.other != null && !revisionChanged(failure.other) && (
          <Failure className="my-0" error={failure.other} title={context ? 'The context was not saved' : 'The context was not created'} />
        )}
        <div className="flex gap-2">
          <WriteButton action={write} type="submit" disabled={save.isPending || !name.trim() || !dirty}>
            {save.isPending ? 'Saving…' : context ? 'Save changes' : 'Create context'}
          </WriteButton>
          <Button asChild variant="outline">
            <Link to={base}>{context ? 'Back' : 'Cancel'}</Link>
          </Button>
        </div>
      </form>
      {deleting && context && (
        <ConfirmDialog
          write={write}
          title={`Delete “${context.name}”?`}
          description="Searches that use it will match nothing."
          action="Delete"
          pendingAction="Deleting…"
          destructive
          pending={remove.isPending}
          error={remove.error}
          errorTitle="The context was not deleted"
          onConfirm={() => remove.mutate()}
          onClose={() => {
            setDeleting(false);
            remove.reset();
          }}
        />
      )}
    </>
  );
}

/** Finds repositories the caller can read and adds them to the draft. */
function AddRepositories({ chosen, onAdd }: { chosen: Repository[]; onAdd: (repository: Repository) => void }) {
  const scope = useSecurityScope();
  const [text, setText] = useState('');
  const q = useDeferredValue(text.trim());
  const results = useQuery({ ...repositoriesQuery(scope, q), enabled: q.length > 0, placeholderData: keepPreviousData });
  const full = chosen.length >= maximumRepositories;
  const found = q ? (results.data?.repositories ?? []) : [];
  return (
    <div className="mb-3 grid max-w-xl gap-1">
      <Input
        value={text}
        onChange={(event) => setText(event.target.value)}
        placeholder="Add repositories"
        aria-label="Add repositories"
        disabled={full}
      />
      {full && <p className="text-muted-foreground">A context holds at most {maximumRepositories.toLocaleString('en-US')} repositories.</p>}
      {found.length > 0 && (
        <ul aria-label="Repositories found" className="grid max-h-60 overflow-y-auto rounded-md border p-1 scrollbar-thin">
          {found.map((repository) => {
            const added = chosen.some((x) => x.repositoryId === repository.repositoryId);
            return (
              <li key={repository.repositoryId} className="flex h-8 items-center gap-2 px-2 text-sm">
                <ForgeIcon provider={repository.provider} className="size-4" />
                <span className="min-w-0 flex-1 truncate font-mono text-xs">{repository.name}</span>
                <Button
                  type="button"
                  variant="ghost"
                  size="sm"
                  disabled={added || full}
                  onClick={() =>
                    onAdd({
                      repositoryId: repository.repositoryId,
                      name: repository.name,
                      provider: repository.provider,
                      status: repository.status,
                    })
                  }
                >
                  {added ? 'Added' : 'Add'}
                </Button>
              </li>
            );
          })}
        </ul>
      )}
      {q && results.data && found.length === 0 && <p className="text-muted-foreground">No matching repositories.</p>}
      {results.isError && <p className="text-muted-foreground">Repositories could not be loaded.</p>}
    </div>
  );
}

function Repositories({ rows, onRemove }: { rows: Repository[]; onRemove?: (repositoryId: string) => void }) {
  return (
    <DataTable
      caption="Repositories"
      rows={rows}
      rowKey={(x) => x.repositoryId}
      empty={<p className="text-muted-foreground">No repositories.</p>}
      columns={[
        {
          header: 'Repository',
          primary: true,
          cell: (x) => (
            <span className="flex min-w-0 items-center gap-2">
              <ForgeIcon provider={x.provider} className="size-4" />
              <span className="truncate font-mono text-xs">{x.name}</span>
            </span>
          ),
        },
        { header: 'Status', cell: (x) => (x.status ? <StatusBadge status={x.status} /> : null) },
        ...(onRemove
          ? [
              {
                header: 'Actions',
                type: 'actions' as const,
                cell: (x: Repository) => (
                  <Button
                    type="button"
                    variant="ghost"
                    size="icon"
                    aria-label={`Remove ${x.name}`}
                    onClick={() => onRemove(x.repositoryId)}
                  >
                    <XIcon />
                  </Button>
                ),
              },
            ]
          : []),
      ]}
    />
  );
}
