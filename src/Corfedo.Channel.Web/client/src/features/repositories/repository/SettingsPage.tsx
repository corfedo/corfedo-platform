import { useId, useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import {
  browserDeleteRepository,
  browserSetRepositoryIndexing,
  browserUpdateIndexConfiguration,
  type BrowserIndexConfiguration,
  type BrowserRepository,
} from '../../../api/generated';
import { responseData } from '../../../api/http';
import { useSecurityScope } from '../../../app/context';
import { offered, useWriteAction, type WriteAction } from '../../../app/writeAction';
import type { SecurityScope } from '../../../app/security';
import { Failure, Loading, Section } from '../../../components/Primitives';
import { ConfirmDialog } from '../../../components/corfedo/ConfirmDialog';
import {
  DialogSetting,
  SettingDialog,
  SettingRow,
  SettingRows,
  SwitchSetting,
  type SettingDialogClose,
} from '../../../components/corfedo/SettingRows';
import { formatDate } from '../../../lib/time';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { tenantQuery } from '../../access/queries';
import { repositoryKeys, indexConfigurationQuery, repositoryConnectionsQuery } from '../data/queries';
import { refSelectorLabel } from '../model';
import { useRepository, useRepositoryFrame } from './context';

const refresh = (scope: SecurityScope) => {
  if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: repositoryKeys.all(scope) });
};

/**
 * The Settings tab: whether the repository is indexed, the ref builds index, the
 * connections that give access to it, and Delete repository, which returns to the repository list of the frame the page is shown in.
 * Indexing and the ref change with the repository's IndexingWrite; deletion needs its AdministrationWrite.
 */
export function SettingsPage() {
  const repository = useRepository();
  const indexing = useWriteAction('IndexingWrite', repository.permissions);
  const administration = useWriteAction('AdministrationWrite', repository.permissions);
  return (
    <>
      <Section title="Indexing">
        <SettingRows>
          <IndexingSetting repository={repository} write={indexing} />
          <RefSetting repository={repository} write={indexing} />
          <ConnectionsSetting repository={repository} />
        </SettingRows>
      </Section>
      {offered(administration) && <DeleteSection repository={repository} />}
    </>
  );
}

function IndexingSetting({ repository, write }: { repository: BrowserRepository; write: WriteAction }) {
  const scope = useSecurityScope();
  const toggle = useMutation({
    mutationFn: (enabled: boolean) =>
      scope.run((signal) =>
        responseData(
          browserSetRepositoryIndexing({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { repositoryId: repository.repositoryId },
            body: { expectedRevision: repository.revision, enabled },
          }),
        ),
      ),
    onSettled: () => refresh(scope),
  });
  return (
    <SwitchSetting
      name="Indexing"
      checked={repository.indexingEnabled}
      disabled={toggle.isPending}
      onRequest={
        offered(write)
          ? (next) => {
              toggle.reset();
              toggle.mutate(next);
            }
          : undefined
      }
      write={write}
      value={
        <>New commits on the indexed ref are indexed.{!repository.indexingEnabled && ' Search keeps using the last indexed commit.'}</>
      }
    >
      {toggle.isError && <Failure className="my-0" error={toggle.error} title="Indexing was not changed" />}
    </SwitchSetting>
  );
}

function RefSetting({ repository, write }: { repository: BrowserRepository; write: WriteAction }) {
  const scope = useSecurityScope();
  const configuration = useQuery(indexConfigurationQuery(scope, repository.repositoryId));
  if (configuration.isPending) return <SettingRow name="Indexed ref" value={<Loading>Loading…</Loading>} />;
  if (configuration.isError)
    return (
      <SettingRow
        name="Indexed ref"
        value={<Failure className="my-0" error={configuration.error} retry={() => void configuration.refetch()} />}
      />
    );
  return (
    <DialogSetting
      name="Indexed ref"
      label="Change indexed ref"
      writable={offered(write)}
      value={<span className="font-mono text-code text-foreground">{refSelectorLabel(configuration.data.refSelector)}</span>}
      dialog={(close) => <RefEditor configuration={configuration.data} onClose={close} />}
    />
  );
}

function RefEditor({ configuration, onClose }: { configuration: BrowserIndexConfiguration; onClose: SettingDialogClose }) {
  const write = useWriteAction('IndexingWrite', useRepository().permissions);
  const scope = useSecurityScope();
  const id = useId();
  const [ref, setRef] = useState(configuration.refSelector);
  const save = useMutation({
    mutationFn: (refSelector: string) =>
      scope.run((signal) =>
        responseData(
          browserUpdateIndexConfiguration({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { repositoryId: configuration.repositoryId },
            body: { expectedRevision: configuration.revision, refSelector, settings: configuration.settings },
          }),
        ),
      ),
    onSuccess: () => onClose('saved'),
    onSettled: () => refresh(scope),
  });
  const submit = () => {
    const value = ref.trim();
    if (value === configuration.refSelector) onClose();
    else save.mutate(value);
  };
  return (
    <SettingDialog
      title="Indexed ref"
      action="Save"
      write={write}
      ready={!!ref.trim()}
      pending={save.isPending}
      error={save.error}
      errorTitle="The ref was not saved"
      onSubmit={submit}
      onClose={onClose}
    >
      <div className="grid gap-1.5">
        <Label htmlFor={id}>Ref</Label>
        <Input
          id={id}
          value={ref}
          autoFocus
          spellCheck={false}
          className="font-mono"
          aria-describedby={`${id}-hint`}
          onChange={(event) => setRef(event.target.value)}
          disabled={save.isPending}
        />
        <p id={`${id}-hint`} className="text-muted-foreground">
          HEAD for the default branch, a full branch or tag name such as refs/heads/main, or a full commit SHA. The next index uses it.
        </p>
      </div>
    </SettingDialog>
  );
}

function ConnectionsSetting({ repository }: { repository: BrowserRepository }) {
  return <SettingRow name="Sources" value={<SourceList repository={repository} />} />;
}

/**
 * The forge connections linked to the repository, in the order builds choose them: the one used for indexing, disabled ones, and, when
 * none can be used, that the enabled ones cannot provide the repository. Names link to the source for actors with `SourcesRead`.
 */
export function SourceList({ repository }: { repository: BrowserRepository }) {
  const scope = useSecurityScope();
  const connections = useQuery(repositoryConnectionsQuery(scope, repository.repositoryId));
  const sourcesReadable = useQuery(tenantQuery(scope)).data?.permissions.includes('SourcesRead') ?? false;
  if (connections.isPending) return <Loading>Loading sources…</Loading>;
  if (connections.isError) return <Failure className="my-0" error={connections.error} retry={() => void connections.refetch()} />;
  const linked = connections.data.connections;
  if (linked.length === 0) return 'No source gives access to this repository. It cannot be indexed until a source links it.';
  const usable = linked.some((connection) => connection.usedForBuilds);
  return (
    <ul className="grid gap-0.5">
      {linked.map((connection) => (
        <li key={connection.forgeConnectionId}>
          {sourcesReadable ? (
            <Link to="/settings/sources/$connectionId" params={{ connectionId: connection.forgeConnectionId }} className="link">
              {connection.name}
            </Link>
          ) : (
            <span className="text-foreground">{connection.name}</span>
          )}
          {connection.usedForBuilds
            ? ' · used for indexing'
            : !connection.enabled
              ? ' · disabled'
              : !usable
                ? ' · cannot provide this repository'
                : ''}
          {connection.missingSince && ` · not found since ${formatDate(connection.missingSince)}`}
        </li>
      ))}
    </ul>
  );
}

function DeleteSection({ repository }: { repository: BrowserRepository }) {
  const [open, setOpen] = useState(false);
  return (
    <Section
      title="Delete repository"
      className="mt-8 border-t pt-6"
      description="Removes the repository and its index from this workspace."
    >
      <Button variant="destructive" className="w-fit" onClick={() => setOpen(true)}>
        Delete repository
      </Button>
      {open && <DeleteRepository repository={repository} onClose={() => setOpen(false)} />}
    </Section>
  );
}

function DeleteRepository({ repository, onClose }: { repository: BrowserRepository; onClose: () => void }) {
  const write = useWriteAction('AdministrationWrite', useRepository().permissions);
  const scope = useSecurityScope();
  const frame = useRepositoryFrame();
  const navigate = useNavigate();
  const id = useId();
  const [typed, setTyped] = useState('');
  const remove = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserDeleteRepository({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { repositoryId: repository.repositoryId },
            body: { expectedRevision: repository.revision },
          }),
        ),
      ),
    // The list the page belongs to opens before the reads are refreshed, so the deleted repository's page does not read it again.
    onSuccess: () =>
      void navigate({
        to: frame === 'settings' ? '/settings/repositories' : '/repositories',
        replace: true,
        state: { repositoryDeleted: `Deleted ${repository.name}.` },
      }).then(() => refresh(scope)),
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Delete ${repository.name}?`}
      description={
        <p>
          Search stops finding it, and citations in conversations and security findings that point to it stop resolving. This cannot be
          undone.
        </p>
      }
      action="Delete repository"
      pendingAction="Deleting…"
      destructive
      pending={remove.isPending}
      ready={typed === repository.name}
      error={remove.error ?? undefined}
      errorTitle="The repository was not deleted"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    >
      <div className="grid gap-1.5">
        <Label htmlFor={id}>
          Type <span className="font-mono">{repository.name}</span> to confirm
        </Label>
        <Input
          id={id}
          value={typed}
          onChange={(event) => setTyped(event.target.value)}
          autoComplete="off"
          spellCheck={false}
          disabled={remove.isPending}
        />
      </div>
    </ConfirmDialog>
  );
}
