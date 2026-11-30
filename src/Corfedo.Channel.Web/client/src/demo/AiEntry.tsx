import { useQuery } from '@tanstack/react-query';
import { useRouteContext } from '@tanstack/react-router';
import { browserSignIn } from '../api/generated';
import { responseData } from '../api/http';
import { capture } from '../app/analytics';
import { useSecurityScope } from '../app/context';
import { currentPath } from '../app/security';
import { signInHref } from '../app/tenants';
import type { Draft } from '../features/conversations/composer/draft';
import { aiSignIn, demoLinks } from './demo';
import { keepQuestion } from './question';
import { Button } from '@/components/ui/button';

/**
 * What a visitor without an AI profile gets when they send: a sign-in with the demo's AI sign-in method, where the workspace has it and the
 * visitor has not used it, keeping their message and its references for when they return; otherwise running Corfedo to ask
 * about their own code.
 */
export function AiEntry({ draft }: { draft: Draft }) {
  const { session } = useRouteContext({ from: '__root__' });
  const scope = useSecurityScope();
  const methods = useQuery({
    queryKey: [...scope.key, 'sign-in-methods'],
    staleTime: Infinity,
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserSignIn({ client: scope.client, signal })), signal),
  }).data?.methods;
  if (!methods) return <p className="text-sm text-muted-foreground">Loading…</p>;
  const sign = aiSignIn(methods, session.connectionId, __CORFEDO_DEMO__.aiSignIn);
  if (sign && 'offered' in sign)
    return (
      <div className="grid gap-3 text-sm">
        <p>Sign in with {sign.offered.label} to send your question. It will be here when you return.</p>
        <Button asChild size="sm" className="justify-self-start">
          <a
            href={signInHref(sign.offered.connectionId, currentPath())}
            onClick={() => {
              keepQuestion(draft);
              capture('ai_sign_in_clicked', { method: sign.offered.label });
            }}
          >
            Sign in with {sign.offered.label}
          </a>
        </Button>
      </div>
    );
  return (
    <div className="grid gap-2 text-sm">
      {sign && <p>You are signed in with {sign.signedIn.label}, but your account cannot use Corfedo AI.</p>}
      <p>
        <a
          href={demoLinks.selfHosting}
          target="_blank"
          rel="noopener"
          className="font-medium link"
          onClick={() => capture('contact_prompt_clicked', { target: 'self-hosting' })}
        >
          Run Corfedo yourself
        </a>{' '}
        to ask about your own code.
      </p>
    </div>
  );
}
