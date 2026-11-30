import { useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import { BanIcon } from 'lucide-react';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { cancelRun, runKeys } from './queries';
import { Button } from '@/components/ui/button';

/**
 * Cancel run on an unfinished run of the workspace's AI traces, for holders of AI management: after confirmation the run ends at once,
 * whichever channel started it, and the runs pages read again. `label` names the run for assistive technology where several are listed.
 */
export function CancelRun({ runId, label, compact = false }: { runId: string; label?: string; compact?: boolean }) {
  const scope = useSecurityScope();
  const write = useWriteAction('AiManage');
  const [confirming, setConfirming] = useState(false);
  const cancel = useMutation({
    mutationFn: () => cancelRun(scope, runId),
    onSuccess: () => {
      if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: runKeys.all(scope) });
      setConfirming(false);
    },
  });
  if (!offered(write)) return null;
  return (
    <>
      <Button
        variant={compact ? 'ghost' : 'outline'}
        size={compact ? 'sm' : 'default'}
        disabled={write.disabled}
        title={write.reason}
        aria-label={label}
        onClick={() => setConfirming(true)}
      >
        <BanIcon />
        Cancel run
      </Button>
      {confirming && (
        <ConfirmDialog
          write={write}
          title="Cancel this run?"
          description={<p>The answer stops now and shows as cancelled. What it did so far stays in the trace.</p>}
          action="Cancel run"
          pendingAction="Cancelling…"
          cancel="Keep running"
          destructive
          pending={cancel.isPending}
          error={cancel.error ?? undefined}
          errorTitle="The run was not cancelled"
          onConfirm={() => cancel.mutate()}
          onClose={() => {
            cancel.reset();
            setConfirming(false);
          }}
        />
      )}
    </>
  );
}
