import { useEffect, useRef } from 'react';
import { Link, useParams, useSearch } from '@tanstack/react-router';
import { useMutation, useQuery } from '@tanstack/react-query';
import { browserCompleteLinkAttempt, browserConfirmLinkRequest, type BrowserLinkCompletion } from '../../api/generated';
import { BrowserError, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { Failure, Loading, PageTitle, Status } from '../../components/Primitives';
import { linkCallback, linkFailure, type LinkMessage } from './links';
import { CallbackLayout } from './parts';
import { providers } from './providers';
import { linkKeys, linkRequestQuery } from './queries';
import { Button } from '@/components/ui/button';
import { WriteButton } from '../../components/corfedo/WriteButton';

function Outcome({ message }: { message: LinkMessage }) {
  return (
    <CallbackLayout>
      <PageTitle title={message.title}>{message.detail}</PageTitle>
      <Button asChild variant="outline" className="w-fit">
        <Link to="/account/connections">Linked accounts</Link>
      </Button>
    </CallbackLayout>
  );
}

/** `/link/:requestId`: shows what confirming the request links and starts the provider sign-in. */
export function LinkRequestPage() {
  const write = useWriteAction();
  const { requestId } = useParams({ from: '/workspace/link/$requestId' });
  const scope = useSecurityScope();
  const request = useQuery(linkRequestQuery(scope, requestId));
  const confirm = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(browserConfirmLinkRequest({ client: scope.client, signal, headers: scope.headers, path: { requestId } })),
      ),
    onSuccess: (result) => {
      if (result.outcome === 'Started' && result.authorizationUrl) window.location.assign(result.authorizationUrl);
    },
  });
  if (request.isPending)
    return (
      <CallbackLayout>
        <Loading>Loading link request…</Loading>
      </CallbackLayout>
    );
  // Expired requests are deleted some days after they expire.
  if (request.error instanceof BrowserError && request.error.status === 404) return <Outcome message={linkFailure('Expired')} />;
  if (request.isError)
    return (
      <CallbackLayout>
        <PageTitle title="Link account" />
        <Failure error={request.error} retry={() => void request.refetch()} />
      </CallbackLayout>
    );
  const ui = providers[request.data.provider],
    signIn = ui.signIn;
  if (request.data.status === 'Expired') return <Outcome message={linkFailure('Expired', ui)} />;
  if (confirm.data && confirm.data.outcome !== 'Started') return <Outcome message={linkFailure(confirm.data.outcome, ui)} />;
  const starting = confirm.isPending || confirm.data?.outcome === 'Started';
  return (
    <CallbackLayout>
      <PageTitle title={`Link your ${ui.account}`}>
        Your questions in {ui.chat} will run with your Corfedo access. Nothing runs until you link.
      </PageTitle>
      <dl className="surface-group grid grid-cols-[max-content_1fr] gap-x-6 gap-y-2 p-4">
        <dt className="text-muted-foreground">{capitalized(ui.peopleWorkspace)}</dt>
        <dd className="font-medium">{request.data.externalWorkspaceName}</dd>
        <dt className="text-muted-foreground">{capitalized(ui.account)}</dt>
        <dd className="font-medium">{request.data.externalDisplayName}</dd>
        <dt className="text-muted-foreground">Corfedo workspace</dt>
        <dd className="font-medium">{scope.tenant?.name}</dd>
      </dl>
      <p className="text-muted-foreground">
        Next, sign in to {signIn} as {request.data.externalDisplayName} to confirm the account.
      </p>
      {confirm.isError && <Failure className="my-0" error={confirm.error} />}
      <WriteButton action={write} className="w-fit" disabled={starting} onClick={() => confirm.mutate()}>
        {starting ? `Opening ${signIn}…` : `Continue to ${signIn}`}
      </WriteButton>
    </CallbackLayout>
  );
}

/** `/link/callback`: completes the attempt the provider returned to, once, and shows the result. */
export function LinkCallbackPage() {
  const callback = linkCallback(useSearch({ strict: false }));
  const scope = useSecurityScope();
  const complete = useMutation({
    mutationFn: ({ attemptId, code }: { attemptId: string; code: string }) =>
      scope.run((signal) =>
        responseData(
          browserCompleteLinkAttempt({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { attemptId },
            body: { code },
          }),
        ),
      ),
    onSuccess: () => {
      if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: linkKeys.links(scope) });
    },
  });
  // An attempt is single-use: a repeated call would report it as expired.
  const started = useRef(false);
  useEffect(() => {
    if (callback.kind !== 'complete' || started.current) return;
    started.current = true;
    complete.mutate({ attemptId: callback.attemptId, code: callback.code });
  }, [callback, complete]);
  if (callback.kind === 'cancelled')
    return <Outcome message={{ title: 'Sign-in cancelled', detail: 'No account was linked. Open the link from the chat to try again.' }} />;
  if (callback.kind === 'invalid')
    return <Outcome message={{ title: 'Link account', detail: 'This address is incomplete. Open the link from the chat again.' }} />;
  if (complete.isError)
    return (
      <CallbackLayout>
        <PageTitle title="Link account" />
        <Failure error={complete.error} />
      </CallbackLayout>
    );
  if (!complete.data)
    return (
      <CallbackLayout>
        <Status>Linking your account…</Status>
      </CallbackLayout>
    );
  return <Outcome message={completion(complete.data)} />;
}

// The completion names its provider unless the attempt no longer exists.
function completion(result: BrowserLinkCompletion): LinkMessage {
  const ui = result.provider ? providers[result.provider] : undefined;
  if (result.outcome !== 'Linked') return linkFailure(result.outcome, ui);
  const chat = ui ? ui.chat : 'the chat';
  return {
    title: 'Account linked',
    detail: result.link
      ? `${result.link.externalDisplayName} in ${result.link.externalWorkspaceName} is linked to your Corfedo account. Ask your question again in ${chat}.`
      : `Your account is linked. Ask your question again in ${chat}.`,
  };
}

const capitalized = (text: string) => text.charAt(0).toUpperCase() + text.slice(1);
