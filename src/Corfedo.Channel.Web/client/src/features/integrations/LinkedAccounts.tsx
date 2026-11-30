import { useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { browserRemoveAccountLink, type BrowserAccountLink } from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { Failure, Loading, Section } from '../../components/Primitives';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { DataTable } from '../../components/corfedo/DataTable';
import { formatDate } from '../../lib/time';
import { providers } from './providers';
import { accountLinksQuery, linkKeys } from './queries';
import { Button } from '@/components/ui/button';

/** The caller's linked chat accounts in this workspace, with Unlink. */
export function LinkedAccounts() {
  const scope = useSecurityScope();
  const links = useQuery(accountLinksQuery(scope));
  const [unlinking, setUnlinking] = useState<BrowserAccountLink | null>(null);
  return (
    <Section title="Linked accounts" className="mb-0" description="Chat accounts whose questions run with your access in this workspace.">
      {links.isPending ? (
        <Loading>Loading linked accounts…</Loading>
      ) : links.isError ? (
        <Failure error={links.error} retry={() => void links.refetch()} />
      ) : links.data.links.length === 0 ? (
        <p className="text-muted-foreground">No linked accounts. Ask Corfedo something in your chat app to link yours.</p>
      ) : (
        <DataTable
          caption="Linked accounts"
          rows={links.data.links}
          rowKey={(link) => link.linkId}
          empty={null}
          columns={[
            { header: 'Account', primary: true, cell: (link) => <span className="font-medium">{link.externalDisplayName}</span> },
            { header: 'Workspace', cell: (link) => `${link.externalWorkspaceName} (${providers[link.provider].name})` },
            { header: 'Linked', type: 'date', cell: (link) => formatDate(link.linkedAt) },
            {
              header: 'Actions',
              type: 'actions',
              cell: (link) => (
                <Button variant="ghost" size="sm" onClick={() => setUnlinking(link)} aria-label={`Unlink ${link.externalDisplayName}`}>
                  Unlink
                </Button>
              ),
            },
          ]}
        />
      )}
      {unlinking && <Unlink link={unlinking} onClose={() => setUnlinking(null)} />}
    </Section>
  );
}

function Unlink({ link, onClose }: { link: BrowserAccountLink; onClose: () => void }) {
  const write = useWriteAction();
  const scope = useSecurityScope();
  const ui = providers[link.provider];
  const remove = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(browserRemoveAccountLink({ client: scope.client, signal, headers: scope.headers, path: { linkId: link.linkId } })),
      ),
    onSuccess: () => {
      if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: linkKeys.links(scope) });
      onClose();
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Unlink ${link.externalDisplayName}?`}
      description={
        <p>
          Questions from this {ui.account} stop running as you. Asking again in {ui.chat} offers to link it again.
        </p>
      }
      action="Unlink"
      pendingAction="Unlinking…"
      destructive
      pending={remove.isPending}
      error={remove.error ?? undefined}
      errorTitle="The account was not unlinked"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}
