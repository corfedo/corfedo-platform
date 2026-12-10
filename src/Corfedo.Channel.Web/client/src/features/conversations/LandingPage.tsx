import { useEffect, useRef, useState } from 'react';
import { useNavigate, useRouteContext } from '@tanstack/react-router';
import { useQuery } from '@tanstack/react-query';
import { useSecurityScope } from '../../app/context';
import { useHandoff } from '../../app/handoff';
import { preferenceKey, usePreference } from '../../app/preferences';
import { clientAccessQuery, hasSignedInClientQuery } from '../connect/queries';
import { SetupPromptPill, useSetupPrompt } from '../connect/SetupPromptPill';
import { Composer, useComposer } from './composer/Composer';
import type { SourceSelection } from './composer/send';
import { conversationKeys } from './data/queries';
import { JumpRow } from './landing/JumpRow';
import { ThreadShell } from './thread/ThreadShell';
import { CorfedoMark } from '@/components/corfedo/brand/CorfedoMark';
import { DismissibleHint } from '@/components/corfedo/DismissibleHint';

/** Landing headings; one is shown per calendar day, so reloading the page keeps the same one. */
const headings = [
  'What do you want to understand?',
  'Where should we start?',
  'What are we digging into today?',
  'Which code should we trace?',
  'What would you like to find out?',
];
const todaysHeading = () => {
  const now = new Date();
  const day = Math.floor(Date.UTC(now.getFullYear(), now.getMonth(), now.getDate()) / 86_400_000);
  return headings[day % headings.length];
};

/**
 * The workspace landing: the setup prompt pill until the actor has signed in a client or dismisses it, the Corfedo mark, the
 * heading and what the build adds under it, the composer, the jump row and what the build adds below it. A sent message shows in the thread's layout at once; once the backend acknowledges it, its
 * thread opens with the message in place, and a refused message returns to the landing's composer. "Ask about …" elsewhere
 * (search results, a preview, a security page) opens this page with its references attached.
 */
export function LandingPage() {
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const [dismissed, dismiss] = usePreference(preferenceKey('connect-prompt-dismissed', scope.session.actorId));
  const connected = useQuery({ ...hasSignedInClientQuery(scope), enabled: dismissed !== 'true' });
  // A signed-in client, even a revoked one, retires the pill like a dismissal, so later visits skip the check.
  useEffect(() => {
    if (connected.data) dismiss('true');
  }, [connected.data, dismiss]);
  const prompt = useSetupPrompt();
  const access = useQuery(clientAccessQuery(scope));
  const checking = dismissed !== 'true' && (connected.isPending || access.isPending);
  const composer = useComposer({
    draftKey: 'new',
    started: async (response, request) => {
      void scope.queries.invalidateQueries({ queryKey: conversationKeys.lists(scope) });
      const conversationId = response.conversationId;
      // The thread opens before the message stops being pending, so the landing does not show again in between.
      if (conversationId)
        await navigate({
          to: '/threads/$threadId',
          params: { threadId: conversationId },
          state: { sent: { conversationId, text: request.text, references: request.references } },
        });
    },
  });
  // A question asked from elsewhere replaces the draft's text and its references join the draft, without sending, also when this page
  // is already shown.
  const { setText, add } = composer;
  useHandoff('ask', ({ question, references }) => {
    references?.forEach(add);
    if (question) setText(question);
  });
  useEffect(() => {
    document.title = ['Ask Corfedo AI', scope.tenant?.name, 'Corfedo'].filter(Boolean).join(' · ');
  }, [scope.tenant?.name]);
  const pending = composer.sender.pending;
  // A message that returns to the composer keeps the sources it was sent with.
  const sentSources = useRef<SourceSelection>(undefined);
  if (pending) sentSources.current = pending.request.sources;
  const [heading] = useState(todaysHeading);
  const { landing: Extra, landingIntro: Intro } = useRouteContext({ from: '__root__' }).parts;
  if (pending)
    return (
      <ThreadShell
        text={pending.request.text}
        references={pending.request.references}
        state={pending.state}
        onRetry={composer.sender.retry}
        composer={<Composer state={composer} placeholder="Ask a follow-up" autoFocus defaults={{ sources: pending.request.sources }} />}
      />
    );
  return (
    <div className="mx-auto flex min-h-full w-full max-w-3xl flex-col justify-center gap-6 px-6 py-10 max-sm:px-4">
      <div className="grid justify-items-center gap-3">
        {dismissed !== 'true' && connected.data === false && prompt && (
          <DismissibleHint
            dismissLabel="Dismiss setup prompt"
            onDismiss={() => dismiss('true')}
            className="mb-3 pl-9 pointer-coarse:pl-12 max-sm:pl-0"
          >
            <SetupPromptPill prompt={prompt} />
          </DismissibleHint>
        )}
        {/* Holds the pill's place while the check runs, so the heading does not move when the pill appears. */}
        {checking && <div aria-hidden="true" className="mb-3 h-9 pointer-coarse:h-10" />}
        <CorfedoMark className="h-8 w-auto text-primary-accent" />
        <h1 tabIndex={-1} className="text-center text-2xl font-semibold text-balance outline-none">
          {heading}
        </h1>
        {Intro && <Intro />}
      </div>
      <Composer
        state={composer}
        placeholder={scope.tenant?.name ? `Ask Corfedo AI in ${scope.tenant.name}` : 'Ask Corfedo AI'}
        autoFocus
        defaults={sentSources.current && { sources: sentSources.current }}
      />
      <JumpRow />
      {Extra && <Extra />}
    </div>
  );
}
