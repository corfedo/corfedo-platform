import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { CheckCircle2Icon, CloudOffIcon, Loader2Icon, WifiOffIcon } from 'lucide-react';
import { connectivity, useConnection, type Connection } from '../connectivity';
import { useNow } from '../../features/runs/useNow';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';

// A connection lost for less than this is not shown, so a single failed request or a fast restart does not flash the banner.
const showAfter = 1_500;
const restoredFor = 2_000,
  leaveDuration = 150;
// Waits at least this long count down; shorter ones read "Reconnecting…", so the text does not change several times a second.
const countdownFrom = 5_000;
// A check that runs longer than this reads "Reconnecting…"; a shorter one keeps the countdown's last second.
const slowCheck = 1_000;

/** What the banner says while Corfedo cannot be reached, given whether the running check has taken long. */
export function unreachableMessage(connection: Extract<Connection, { state: 'unreachable' }>, now: number, slow: boolean) {
  const counting = connection.retryAt !== undefined && (connection.wait ?? 0) >= countdownFrom && !(connection.checking && slow);
  // The remaining time never exceeds the wait, which a clock read before the wait began would show.
  const remaining = counting ? Math.min(connection.retryAt! - now, connection.wait!) : 0;
  return counting
    ? { counting, text: `Trying again in ${Math.max(1, Math.round(remaining / 1_000))} s.` }
    : { counting, text: 'Reconnecting…' };
}

type Phase = 'hidden' | 'lost' | 'restored' | 'leaving';

/**
 * The global offline banner: it floats at the top of the window over the page, which
 * keeps its data. It appears once the connection has been lost for a moment, says when the next check runs, and "Try now" checks at once.
 * Once Corfedo answers again it says so briefly at the same width, then fades out.
 */
export function ConnectionBanner() {
  const connection = useConnection();
  const lost = connection.state !== 'online';
  const [phase, setPhase] = useState<Phase>('hidden');
  useEffect(() => {
    const after = (next: Phase, milliseconds: number) => {
      const timer = window.setTimeout(() => setPhase(next), milliseconds);
      return () => window.clearTimeout(timer);
    };
    if (lost) {
      if (phase === 'hidden') return after('lost', showAfter);
      if (phase !== 'lost') setPhase('lost');
      return;
    }
    if (phase === 'lost') setPhase('restored');
    else if (phase === 'restored') return after('leaving', restoredFor);
    else if (phase === 'leaving') return after('hidden', leaveDuration);
  }, [lost, phase]);

  const checking = connection.state === 'unreachable' && connection.checking;
  const [slow, setSlow] = useState(false);
  useEffect(() => {
    if (!checking) {
      setSlow(false);
      return;
    }
    const timer = window.setTimeout(() => setSlow(true), slowCheck);
    return () => window.clearTimeout(timer);
  }, [checking]);
  const counting = connection.state === 'unreachable' && (connection.wait ?? 0) >= countdownFrom;
  // A quarter-second tick with rounding shows each second for about a second.
  const now = useNow(phase === 'lost' && counting ? 250 : undefined);

  // The width while the connection is lost, kept when it turns into "Connected again" so the banner does not collapse.
  const banner = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState<number>();
  useLayoutEffect(() => {
    if (phase === 'lost' && banner.current) setWidth(banner.current.offsetWidth);
  });

  if (phase === 'hidden') return null;
  const shown: Connection['state'] = phase === 'lost' ? connection.state : 'online';
  const message =
    shown === 'offline'
      ? { counting: false, text: 'You are offline. Corfedo reconnects when your connection returns.' }
      : connection.state === 'unreachable' && shown === 'unreachable'
        ? unreachableMessage(connection, now, slow)
        : { counting: false, text: 'Connected again.' };
  const Icon = shown === 'offline' ? WifiOffIcon : shown === 'online' ? CheckCircle2Icon : message.counting ? CloudOffIcon : Loader2Icon;
  return (
    <div
      ref={banner}
      role="status"
      data-connection={shown}
      data-state={phase === 'leaving' ? 'closed' : 'open'}
      style={shown === 'online' && width ? { minWidth: width } : undefined}
      className={cn(
        `fixed top-3 left-1/2 z-50 flex w-max max-w-[calc(100%-2rem)] -translate-x-1/2 items-center gap-x-3 gap-y-1 rounded-lg border
    px-4 py-2 text-sm shadow-sm transition-colors duration-150 ease-out max-sm:flex-wrap motion-reduce:animate-none
    data-[state=open]:animate-in data-[state=open]:fade-in-0 data-[state=open]:slide-in-from-top-2 data-[state=open]:duration-200
    data-[state=closed]:animate-out data-[state=closed]:fade-out-0 data-[state=closed]:fill-mode-forwards data-[state=closed]:duration-150`,
        shown === 'online' ? 'justify-center bg-success-container' : 'bg-warning-container',
      )}
    >
      <Icon
        className={cn(
          'size-4 shrink-0',
          shown === 'online' ? 'text-success' : 'text-warning',
          Icon === Loader2Icon && 'animate-spin motion-reduce:animate-none',
        )}
        aria-hidden="true"
      />
      {/* The countdown has a fixed width, so the banner keeps its size while it counts. */}
      <p className="min-w-0 max-sm:flex-1">
        {shown === 'unreachable' ? (
          <>
            Cannot reach Corfedo. <span className="inline-block min-w-[15ch] tabular">{message.text}</span>
          </>
        ) : (
          message.text
        )}
      </p>
      {shown === 'unreachable' && (
        <Button type="button" variant="link" size="sm" className="h-auto p-0" onClick={() => connectivity.retry()}>
          Try now
        </Button>
      )}
    </div>
  );
}
