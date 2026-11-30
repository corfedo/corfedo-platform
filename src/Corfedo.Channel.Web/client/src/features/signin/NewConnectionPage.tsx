import { useMutation } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { LogInIcon } from 'lucide-react';
import { browserCreateSignInConnection, type BrowserSignInTemplate } from '../../api/generated';
import { NetworkError, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { Callout, Failure, PageTitle } from '../../components/Primitives';
import { LinkTile, linkTileGrid } from '../../components/corfedo/LinkTile';
import { BrandMark } from '../../components/corfedo/brand/BrandMark';
import { ConnectionForm } from '../setup/ConnectionForm';
import {
  configurationOf,
  newDraft,
  signInMarks,
  signInOptions,
  templates,
  type ConnectionDraft,
  type SignInOption,
} from '../setup/templates';
import { refreshSignIn } from './queries';
import { cn } from '@/lib/utils';

/** The identity provider's logo; the bundled account service shows a generic icon. */
export function SignInIcon({ template, className = 'size-6' }: { template: BrowserSignInTemplate; className?: string }) {
  const mark = signInMarks[template];
  return mark ? (
    <BrandMark mark={mark} className={className} />
  ) : (
    <LogInIcon className={cn('shrink-0 text-foreground', className)} aria-hidden="true" />
  );
}

const signInLink = (
  <Link to="/settings/sign-in" className="hover:underline">
    Sign-in
  </Link>
);
const readOnly = <p className="text-muted-foreground">Only administrators can add sign-in connections.</p>;

/**
 * `/settings/sign-in/new`: one tile per identity provider. The bundled account service is not offered: its metadata and secret file
 * reach only `/setup`, while this create request carries the configuration and the secret.
 */
export function SignInPickerPage() {
  const writable = offered(useWriteAction('SignInWrite'));
  return (
    <>
      <PageTitle title="Add sign-in connection" trail={signInLink}>
        {writable && 'Where members sign in. You choose who can join on the next page.'}
      </PageTitle>
      {writable ? (
        <nav aria-label="Identity providers">
          <ul className={linkTileGrid}>
            {signInOptions.map((option) => (
              <li key={option.slug} className="grid">
                <LinkTile
                  to="/settings/sign-in/new/$template"
                  params={{ template: option.slug }}
                  icon={<SignInIcon template={option.template} />}
                  title={templates[option.template].label}
                  line={option.line}
                />
              </li>
            ))}
          </ul>
        </nav>
      ) : (
        readOnly
      )}
    </>
  );
}

/** `/settings/sign-in/new/<provider>`: the numbered setup steps; Save draft creates a draft connection and opens its page. */
export function SignInSetupPage({ option }: { option: SignInOption }) {
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const write = useWriteAction('SignInWrite');
  const writable = offered(write);
  const label = templates[option.template].label;
  const create = useMutation({
    mutationFn: (draft: ConnectionDraft) =>
      scope.run((signal) =>
        responseData(
          browserCreateSignInConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: { name: draft.name.trim(), configuration: configurationOf(draft), clientSecret: draft.clientSecret },
          }),
        ),
      ),
    onSuccess: (result) => {
      refreshSignIn(scope);
      void navigate({ to: '/settings/sign-in/$connectionId', params: { connectionId: result.connectionId }, replace: true });
    },
  });
  const unconfirmed = create.error instanceof NetworkError && create.error.unconfirmed;
  const trail = (
    <>
      {signInLink}
      <span aria-hidden="true"> / </span>
      <Link to="/settings/sign-in/new" className="hover:underline">
        Add connection
      </Link>
    </>
  );
  return (
    <div className="max-w-3xl">
      <PageTitle title={label} page={`${label} · Add sign-in connection`} trail={trail} icon={<SignInIcon template={option.template} />}>
        {option.summary}
      </PageTitle>
      {!writable ? (
        readOnly
      ) : (
        <ConnectionForm
          option={option}
          initial={newDraft(option.template)}
          existing={false}
          busy={create.isPending}
          write={write}
          submit={(draft) => create.mutate(draft)}
          cancel={() => void navigate({ to: '/settings/sign-in' })}
          notice={
            unconfirmed ? (
              <Callout tone="warning" alert title="We could not confirm this change.">
                The connection may have been saved. Check{' '}
                <Link to="/settings/sign-in" className="link">
                  Sign-in
                </Link>{' '}
                before saving again. Your entries are kept.
              </Callout>
            ) : (
              create.isError && <Failure className="my-0" error={create.error} title="The connection was not saved" />
            )
          }
        />
      )}
    </div>
  );
}
