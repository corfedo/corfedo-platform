import { useState, type ReactNode } from 'react';
import { useMutation, useQuery, type UseQueryResult } from '@tanstack/react-query';
import type { BrowserDismissalReason, BrowserSecurityFindingDetail } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { offered, useWriteAction, type WriteAction } from '../../../app/writeAction';
import { Failure } from '../../../components/Primitives';
import { WriteButton, WriteMenuItem } from '../../../components/corfedo/WriteButton';
import { Button } from '@/components/ui/button';
import { Label } from '@/components/ui/label';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { Textarea } from '@/components/ui/textarea';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { DropdownMenuItem } from '@/components/ui/dropdown-menu';
import { cn } from '@/lib/utils';
import { conflict, dismissFinding, refreshSecurity, reopenFinding } from '../data/queries';
import { day, dismissalReason, type FindingKey, plural } from '../model';
import { mono } from '../parts';
import { repositoryQuery } from '../../repositories/data/queries';

const changedMessage = 'This finding changed. Review it before trying again.';

const reasonOptions: { value: BrowserDismissalReason; label: string }[] = [
  { value: 'FalsePositive', label: 'False positive' },
  { value: 'NotUsed', label: 'Not used' },
  { value: 'RiskAccepted', label: 'Risk accepted' },
];

/** What a dismissal covers: this finding only, and the other unresolved instances of its advisory in the repository that stay as they are. */
function DismissScope({ detail }: { detail: BrowserSecurityFindingDetail }) {
  const finding = detail.finding;
  const others = detail.relatedFindings.filter((other) => other.state === 'Open' || other.state === 'Uncertain').length;
  return (
    <p className="text-sm">
      Dismisses{' '}
      <span className={mono}>
        {finding.packageName} {finding.subject}
      </span>{' '}
      in <span className={mono}>{finding.manifestPath}</span> of {finding.repositoryName}.
      {others > 0 &&
        ` ${plural(others, 'other instance', 'other instances')} of this advisory in this repository ${others === 1 ? 'is' : 'are'} not dismissed.`}
    </p>
  );
}

function DismissDialog({
  open,
  pending,
  write,
  scope,
  onOpenChange,
  onDismiss,
}: {
  open: boolean;
  pending: boolean;
  write: WriteAction;
  scope: ReactNode;
  onOpenChange: (open: boolean) => void;
  onDismiss: (reason: BrowserDismissalReason, comment?: string) => void;
}) {
  const [reason, setReason] = useState<BrowserDismissalReason>('FalsePositive');
  const [comment, setComment] = useState('');
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Dismiss finding</DialogTitle>
          <DialogDescription>
            If newer commits still use this version, the finding stays dismissed. A new manifest, version or advisory opens a new finding.
          </DialogDescription>
        </DialogHeader>
        {scope}
        <RadioGroup value={reason} onValueChange={(value) => setReason(value as BrowserDismissalReason)} className="gap-2">
          {reasonOptions.map((option) => (
            <Label key={option.value} className="flex items-center gap-2 font-normal">
              <RadioGroupItem value={option.value} />
              {option.label}
            </Label>
          ))}
        </RadioGroup>
        <div className="grid gap-1.5">
          <Label htmlFor="dismiss-comment">
            Comment <span className="font-normal text-muted-foreground">(optional)</span>
          </Label>
          <Textarea id="dismiss-comment" rows={3} maxLength={2000} value={comment} onChange={(event) => setComment(event.target.value)} />
        </div>
        <DialogFooter>
          <Button variant="outline" onClick={() => onOpenChange(false)}>
            Cancel
          </Button>
          <WriteButton action={write} disabled={pending} onClick={() => onDismiss(reason, comment.trim() || undefined)}>
            {pending ? 'Dismissing…' : 'Dismiss finding'}
          </WriteButton>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

/**
 * Dismiss and Reopen of a finding at the revision shown, offered with SecurityWrite on its repository. A stale revision reloads the
 * finding and asks for a review before another attempt; success refreshes the security reads, so the finding shows its new state.
 */
export function useTriage(key: FindingKey, query: UseQueryResult<BrowserSecurityFindingDetail>) {
  const scope = useSecurityScope();
  const repository = useQuery(repositoryQuery(scope, key.repositoryId));
  const [dismissing, setDismissing] = useState(false);
  const [changed, setChanged] = useState(false);
  const onError = (error: unknown) => {
    if (conflict(error)) {
      setChanged(true);
      setDismissing(false);
      void query.refetch();
    }
  };
  const onSuccess = () => {
    setChanged(false);
    setDismissing(false);
    refreshSecurity(scope);
  };
  const dismiss = useMutation({
    mutationFn: ({ reason, comment }: { reason: BrowserDismissalReason; comment?: string }) =>
      dismissFinding(scope, key, { reason, comment, expectedRevision: query.data!.finding.revision }),
    onSuccess,
    onError,
  });
  const reopen = useMutation({ mutationFn: () => reopenFinding(scope, key, query.data!.finding.revision), onSuccess, onError });
  const failed = [dismiss, reopen].find((mutation) => mutation.isError && !conflict(mutation.error));
  const state = query.data?.finding.state;
  const write = useWriteAction('SecurityWrite', repository.data?.permissions ?? []);
  return {
    write,
    allowed: offered(write),
    dismissing,
    setDismissing,
    changed,
    failed,
    dismiss,
    reopen,
    canDismiss: state === 'Open' || state === 'Uncertain',
    canReopen: state === 'Dismissed',
  };
}

type Triage = ReturnType<typeof useTriage>;

/** Triage feedback: a changed revision, a failure, and the dismissal with Reopen. */
export function TriageState({ triage, detail, className }: { triage: Triage; detail: BrowserSecurityFindingDetail; className?: string }) {
  const dismissal = detail.finding.state === 'Dismissed' ? detail.dismissal : undefined;
  return (
    <>
      {triage.changed && (
        <p role="status" className={cn('rounded-lg bg-warning-container px-4 py-3 text-foreground', className)}>
          {changedMessage}
        </p>
      )}
      {triage.failed && <Failure className={className} error={triage.failed.error} />}
      {dismissal && (
        <div role="status" className={cn('flex flex-wrap items-center gap-3 rounded-lg border bg-card px-4 py-3', className)}>
          <span className="flex-1">
            Dismissed as <strong className="font-medium">{dismissalReason(dismissal.reason)}</strong> by{' '}
            {dismissal.dismissedByName ?? 'a former member'} on {day(dismissal.dismissedAt)}
            {dismissal.comment && <span className="block text-muted-foreground">{dismissal.comment}</span>}
          </span>
          {triage.allowed && (
            <WriteButton
              action={triage.write}
              variant="outline"
              size="sm"
              disabled={triage.reopen.isPending}
              onClick={() => triage.reopen.mutate()}
            >
              {triage.reopen.isPending ? 'Reopening…' : 'Reopen'}
            </WriteButton>
          )}
        </div>
      )}
      <DismissDialog
        open={triage.dismissing}
        pending={triage.dismiss.isPending}
        write={triage.write}
        scope={<DismissScope detail={detail} />}
        onOpenChange={triage.setDismissing}
        onDismiss={(reason, comment) => triage.dismiss.mutate({ reason, comment })}
      />
    </>
  );
}

/** Dismiss or Reopen as menu items, for the finding page and its preview. */
export function TriageItems({ triage }: { triage: Triage }) {
  if (!triage.allowed) return null;
  return triage.canReopen ? (
    <WriteMenuItem action={triage.write} disabled={triage.reopen.isPending} onSelect={() => triage.reopen.mutate()}>
      Reopen finding
    </WriteMenuItem>
  ) : triage.canDismiss ? (
    <DropdownMenuItem onSelect={() => triage.setDismissing(true)}>Dismiss finding…</DropdownMenuItem>
  ) : null;
}
