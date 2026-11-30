import { useEffect, useId, useRef, useState } from 'react';
import { Link, useParams } from '@tanstack/react-router';
import { useMutation, useQuery } from '@tanstack/react-query';
import { PlusIcon } from 'lucide-react';
import { browserCreatePersonalApiKey } from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { Failure, Loading } from '../../components/Primitives';
import { ApiKeyForm, type ApiKeyDraft } from './ApiKeyForm';
import { KeyFileDownload } from './KeyFileDownload';
import { buildKeyFile, creationBody, generateApiKey, keyFileName, type KeyFile } from './keyFile';
import { creationBlock, keyAction } from './policy';
import { connectKeys, personalPolicyQuery } from './queries';
import { clientAgentStatusQuery, useWorkspaceNetworks } from '../settings/queries';
import { Button } from '@/components/ui/button';

/** Shared state of one "Create API key" action and the form it reveals inline. */
export type KeyCreation = ReturnType<typeof useKeyCreation>;

export function useKeyCreation() {
  const [open, setOpen] = useState(false);
  const trigger = useRef<HTMLButtonElement>(null);
  const panelId = useId();
  return {
    open,
    panelId,
    trigger,
    show: () => setOpen(true),
    /** Collapses the form, dropping any unsaved draft or created key, and returns focus to the action. */
    close: () => {
      setOpen(false);
      requestAnimationFrame(() => trigger.current?.focus());
    },
  };
}

/**
 * The "Create API key" action. When personal API keys are turned off for the caller the action is replaced by that
 * statement and no form is offered.
 */
export function CreateApiKeyAction({ creation, variant = 'default' }: { creation: KeyCreation; variant?: 'default' | 'outline' }) {
  const scope = useSecurityScope();
  const action = keyAction(useQuery(personalPolicyQuery(scope)));
  if (action.kind === 'disabled') return <p className="text-muted-foreground">Personal API keys are turned off for this workspace.</p>;
  return (
    <Button
      ref={creation.trigger}
      type="button"
      variant={variant}
      aria-expanded={creation.open}
      aria-controls={creation.panelId}
      onClick={creation.show}
    >
      <PlusIcon />
      Create API key
    </Button>
  );
}

/** The inline form revealed by the action, replaced after creation by the one-time key-file download. */
export function CreateApiKeyPanel({ creation, manageLink = true }: { creation: KeyCreation; manageLink?: boolean }) {
  if (!creation.open) return null;
  return (
    <div id={creation.panelId} role="region" aria-label="Create API key" className="rounded-xl border bg-card p-4 max-sm:p-3">
      <KeyCreationBody creation={creation} manageLink={manageLink} />
    </div>
  );
}

function KeyCreationBody({ creation, manageLink }: { creation: KeyCreation; manageLink: boolean }) {
  const scope = useSecurityScope();
  const policy = useQuery(personalPolicyQuery(scope));
  const agents = useQuery(clientAgentStatusQuery(scope));
  const workspaceNetworks = useWorkspaceNetworks();
  const action = keyAction(policy);
  // The private key exists only in this state; collapsing the panel unmounts it.
  const [created, setCreated] = useState<{ file: KeyFile; name: string } | null>(null);
  const label = useRef<HTMLInputElement>(null);
  const formShown = action.kind === 'available' && !created;
  useEffect(() => {
    if (formShown) label.current?.focus();
  }, [formShown]);
  const create = useMutation({
    mutationFn: async (draft: ApiKeyDraft) => {
      const { publicKey, privateKey } = await generateApiKey();
      const key = await scope.run((signal) =>
        responseData(
          browserCreatePersonalApiKey({ client: scope.client, signal, headers: scope.headers, body: creationBody(draft, publicKey) }),
        ),
      );
      return { file: buildKeyFile(key, privateKey), name: keyFileName(key.label, key.clientId) };
    },
    onSuccess: (result) => {
      scope.assertCurrent();
      setCreated(result);
    },
    onError: (error) => {
      if (creationBlock(error) === 'disabled') void scope.queries.invalidateQueries({ queryKey: connectKeys.policy(scope) });
    },
    onSettled: () => {
      if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: connectKeys.connections(scope) });
    },
  });
  if (created) return <KeyFileDownload file={created.file} fileName={created.name} onDone={creation.close} />;
  if (action.kind === 'pending') return <Loading>Loading API key policy…</Loading>;
  if (action.kind === 'failed') return <Failure className="my-0" error={action.error} retry={() => void policy.refetch()} />;
  if (action.kind === 'disabled') return <p role="status">Personal API keys are turned off for this workspace.</p>;
  const block = creationBlock(create.error);
  return (
    <ApiKeyForm
      ref={label}
      policy={action.policy}
      aiAvailable={agents.data?.api ?? false}
      workspaceNetworks={workspaceNetworks}
      submitting={create.isPending}
      onSubmit={(draft) => create.mutate(draft)}
      onCancel={creation.close}
    >
      {create.isError &&
        (block === 'limit' ? (
          <p role="alert" className="text-danger">
            You have reached the maximum number of active API keys. Revoke a key you no longer use, then try again.
            {manageLink && (
              <>
                {' '}
                <Link to="/account/connections" className="font-medium link">
                  Manage connections
                </Link>
              </>
            )}
          </p>
        ) : (
          <Failure className="my-0" error={create.error} />
        ))}
    </ApiKeyForm>
  );
}
