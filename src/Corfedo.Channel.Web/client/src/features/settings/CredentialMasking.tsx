import { useState, type ReactNode } from 'react';
import { Link } from '@tanstack/react-router';
import { queryOptions, useMutation, useQuery } from '@tanstack/react-query';
import { TriangleAlertIcon } from 'lucide-react';
import { browserBuildInputProgress, browserChangeCredentialMasking, type BrowserCredentialMasking } from '../../api/generated';
import { BrowserError, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import type { SecurityScope } from '../../app/security';
import { useWriteAction } from '../../app/writeAction';
import { Failure } from '../../components/Primitives';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { SettingRows, SwitchSetting } from '../../components/corfedo/SettingRows';
import { docsUrl } from '../connect/docs';
import { progressParts } from './maskingProgress';

const progressKey = (scope: SecurityScope) => [...scope.key, 'settings', 'build-inputs', 'progress'] as const;

/** How many repositories are built with the workspace's current inputs, read again every 30 s while some are not. */
const progressQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: progressKey(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserBuildInputProgress({ client: scope.client, signal })), signal),
    refetchInterval: (query) => (query.state.data && Number(query.state.data.current) < Number(query.state.data.total) ? 30_000 : false),
  });

/**
 * Credential masking, for people who change workspace settings: the switch, the
 * installation's requirement, the consequence while off, a confirmation before turning it off, and the rebuild progress after a change.
 */
export function CredentialMasking({ setting }: { setting: BrowserCredentialMasking }) {
  const write = useWriteAction('SettingsWrite');
  const scope = useSecurityScope();
  const progress = useQuery(progressQuery(scope));
  const [confirming, setConfirming] = useState(false);
  const change = useMutation({
    mutationFn: (enabled: boolean) =>
      scope.run((signal) =>
        responseData(browserChangeCredentialMasking({ client: scope.client, signal, headers: scope.headers, body: { enabled } })),
      ),
    onSuccess: () => setConfirming(false),
    onSettled: () => (scope.signal.aborted ? undefined : scope.queries.invalidateQueries({ queryKey: scope.key })),
  });
  const request = (enabled: boolean) => {
    change.reset();
    if (enabled) change.mutate(true);
    else setConfirming(true);
  };
  const parts = progress.data && progressParts(progress.data);
  return (
    <SettingRows>
      <SwitchSetting
        name="Mask credentials in indexed code"
        checked={setting.enabled}
        write={write}
        disabled={setting.forced || change.isPending}
        onRequest={setting.forced ? undefined : request}
        value={
          <>
            Tokens, private keys and passwords found in code are hidden from search, reads and AI.{' '}
            <a className="link" href={`${docsUrl}/workspace/privacy/credential-masking/`} target="_blank" rel="noreferrer">
              Learn more
            </a>
            {setting.forced && <span className="block">Your installation requires this.</span>}
          </>
        }
      >
        {(!setting.enabled || parts || (change.isError && !confirming)) && (
          <div className="grid gap-3">
            {!setting.enabled && (
              <p role="status" className="flex items-center gap-2 rounded-lg bg-warning-container px-3 py-2 text-warning">
                <TriangleAlertIcon className="size-4 shrink-0" aria-hidden="true" />
                <span className="text-foreground">Credentials in your code can be found by search and sent to AI providers.</span>
              </p>
            )}
            {parts && (
              <p className="text-muted-foreground">
                {parts.done}
                {[parts.pending, parts.failed, parts.paused].some(Boolean) && (
                  <>
                    {' '}
                    {joined([
                      parts.pending,
                      parts.failed && (
                        <Link key="failed" className="link" to="/settings/repositories" search={{ status: 'failed' }}>
                          {parts.failed}
                        </Link>
                      ),
                      parts.paused && (
                        <Link key="paused" className="link" to="/settings/repositories">
                          {parts.paused}
                        </Link>
                      ),
                    ])}
                    .
                  </>
                )}{' '}
                Repositories keep their earlier index until they are updated.
              </p>
            )}
            {change.isError && !confirming && (
              <Failure
                className="my-0"
                error={change.error}
                title={
                  change.error instanceof BrowserError && change.error.status === 409
                    ? 'Your installation requires credential masking.'
                    : 'The setting was not saved'
                }
              />
            )}
          </div>
        )}
      </SwitchSetting>
      {confirming && (
        <ConfirmDialog
          title="Turn off credential masking?"
          destructive
          action="Turn off"
          pendingAction="Turning off…"
          write={write}
          description={
            <p>
              Credentials in your code become searchable and readable after each repository is indexed again. Corfedo AI may send them to
              your AI provider.
            </p>
          }
          pending={change.isPending}
          error={change.error ?? undefined}
          errorTitle="Credential masking was not turned off"
          onConfirm={() => change.mutate(false)}
          onClose={() => {
            setConfirming(false);
            change.reset();
          }}
        />
      )}
    </SettingRows>
  );
}

/** The present items joined with commas. */
function joined(items: (ReactNode | undefined)[]) {
  return items.filter(Boolean).flatMap((item, index) => (index === 0 ? [item] : [', ', item]));
}
