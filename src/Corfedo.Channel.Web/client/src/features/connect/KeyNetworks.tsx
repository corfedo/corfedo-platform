import { useState, type FormEvent } from 'react';
import { useMutation } from '@tanstack/react-query';
import { browserSetApiKeyNetworks, type BrowserClientConnection } from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import type { WriteAction } from '../../app/writeAction';
import { Failure } from '../../components/Primitives';
import { useReturnFocus } from '../../components/corfedo/dialogs';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { draftNetworks, NetworkFields, networkDraft } from '../settings/NetworkFields';
import { listsOverlap, maximumKeyNetworks } from '../settings/networks';
import { useWorkspaceNetworks } from '../settings/queries';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';

/** A key's own allowed networks in a sentence, for tables. */
export function keyNetworksSummary(key: BrowserClientConnection) {
  return key.networks ? key.networks.join(', ') : 'Any network the workspace allows';
}

/**
 * Changes an API key's own allowed networks, saved with the key's revision. `onSaved` runs after the change, so the caller reloads the
 * key's list. `write` says whether the change can be saved; the caller's own keys can be by default.
 */
export function KeyNetworksDialog({
  apiKey,
  name,
  write = { disabled: false },
  onClose,
  onSaved,
}: {
  apiKey: BrowserClientConnection;
  name: string;
  write?: WriteAction;
  onClose: () => void;
  onSaved: () => void;
}) {
  useReturnFocus();
  const scope = useSecurityScope();
  const workspaceNetworks = useWorkspaceNetworks();
  const [draft, setDraft] = useState(() => networkDraft(apiKey.networks));
  const [attempted, setAttempted] = useState(false);
  const result = draftNetworks(draft, maximumKeyNetworks);
  const worksNowhere =
    !result.problem && result.networks && workspaceNetworks && listsOverlap(result.networks, workspaceNetworks) === false;
  const save = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetApiKeyNetworks({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { clientConnectionId: apiKey.clientConnectionId },
            body: { networks: result.networks, expectedRevision: apiKey.revision },
          }),
        ),
      ),
    onSuccess: () => {
      onSaved();
      onClose();
    },
  });
  const submit = (event: FormEvent) => {
    event.preventDefault();
    setAttempted(true);
    if (!result.problem) save.mutate();
  };
  return (
    <Dialog
      open
      onOpenChange={(open) => {
        if (!open && !save.isPending) onClose();
      }}
    >
      <DialogContent>
        <form noValidate onSubmit={submit} className="grid gap-4">
          <DialogHeader>
            <DialogTitle>Allowed networks of {name}</DialogTitle>
            <DialogDescription>Where the key can be used from, within the networks the workspace allows.</DialogDescription>
          </DialogHeader>
          <NetworkFields
            draft={draft}
            onChange={setDraft}
            anyLabel="Any network the workspace allows"
            maximum={maximumKeyNetworks}
            problem={attempted ? result.problem : undefined}
          />
          {worksNowhere && (
            <p role="alert" className="text-warning">
              This key won’t work from any network. None of these networks are allowed for the workspace.
            </p>
          )}
          {save.isError && (
            <Failure
              className="my-0"
              error={save.error}
              title="The change was not saved"
              changed="The key changed meanwhile. Close and try again."
            />
          )}
          <DialogFooter>
            <Button type="button" variant="outline" disabled={save.isPending} onClick={onClose}>
              Cancel
            </Button>
            <WriteButton action={write} type="submit" disabled={save.isPending}>
              {save.isPending ? 'Saving…' : 'Save'}
            </WriteButton>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
