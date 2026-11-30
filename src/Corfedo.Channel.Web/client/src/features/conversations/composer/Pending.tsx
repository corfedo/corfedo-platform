import type { PendingMessage } from './send';
import { Button } from '@/components/ui/button';

/** A message before its acknowledgement: "Sending…", or a send without an answer that Retry resends with the same client message ID. */
export function Pending({ pending, onRetry }: { pending: PendingMessage; onRetry: () => void }) {
  return (
    <div className="ml-auto grid max-w-[85%] justify-items-end gap-1">
      <div className="rounded-xl bg-muted px-4 py-2.5 text-base leading-7 wrap-break-word whitespace-pre-wrap opacity-70">
        {pending.request.text}
      </div>
      {pending.state === 'sending' ? (
        <p role="status" className="text-sm text-muted-foreground">
          Sending…
        </p>
      ) : (
        <p role="alert" className="flex items-center gap-2 text-sm text-muted-foreground">
          Corfedo could not confirm that the message was sent.
          <Button variant="link" size="sm" className="h-auto p-0" onClick={onRetry}>
            Retry
          </Button>
        </p>
      )}
    </div>
  );
}
