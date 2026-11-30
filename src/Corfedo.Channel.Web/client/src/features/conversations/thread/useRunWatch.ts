import { useCallback, useEffect, useRef, useState } from 'react';
import { useSecurityScope } from '../../../app/context';
import { watchRun, type RunView, type WatchConnection } from '../../ai/runStream';

/**
 * Follows a run in progress through one subscription, which closes with the page or another run, never the run itself. `ended` runs
 * once the watch reports the terminal state. "Retry now" ends a reconnect wait early.
 */
export function useRunWatch(runId: string | undefined, ended: () => void) {
  const scope = useSecurityScope();
  const [view, setView] = useState<{ runId: string; view: RunView }>();
  const [connection, setConnection] = useState<WatchConnection>();
  const [failure, setFailure] = useState<unknown>();
  const wake = useRef<() => void>(undefined);
  const done = useRef(ended);
  done.current = ended;

  useEffect(() => {
    if (!runId) return;
    const controller = new AbortController();
    setView(undefined);
    setFailure(undefined);
    // A reconnect wait that "Retry now" can end early.
    const delay = (milliseconds: number, signal: AbortSignal) =>
      new Promise<void>((resolve, reject) => {
        const finish = () => {
          window.clearTimeout(timer);
          wake.current = undefined;
          signal.removeEventListener('abort', abort);
          resolve();
        };
        const abort = () => {
          window.clearTimeout(timer);
          reject(signal.reason);
        };
        const timer = window.setTimeout(finish, milliseconds);
        wake.current = finish;
        signal.addEventListener('abort', abort, { once: true });
      });
    watchRun(scope, runId, (next) => setView({ runId, view: next }), controller.signal, { delay, onConnection: setConnection })
      .then(() => {
        if (!controller.signal.aborted) done.current();
      })
      .catch((error) => {
        if (!controller.signal.aborted) setFailure(error);
      });
    return () => controller.abort();
  }, [scope, runId]);

  return {
    view: view?.runId === runId ? view?.view : undefined,
    reconnecting: connection === 'reconnecting',
    failure,
    retryNow: useCallback(() => wake.current?.(), []),
  };
}
