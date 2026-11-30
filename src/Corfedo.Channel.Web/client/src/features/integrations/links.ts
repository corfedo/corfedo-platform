import type { BrowserLinkConfirmOutcome, BrowserLinkOutcome } from '../../api/generated';
import type { IntegrationProviderUi } from './providers';

/** A linking result as the page shows it: a heading and one sentence. */
export type LinkMessage = { title: string; detail: string };

/**
 * Why a link was not made, with what to do next. Without the provider, which a link request
 * that no longer exists does not name, the page refers to the chat the link came from.
 */
export function linkFailure(
  outcome: Exclude<BrowserLinkOutcome, 'Linked'> | Exclude<BrowserLinkConfirmOutcome, 'Started'>,
  provider?: Pick<IntegrationProviderUi, 'name' | 'chat' | 'signIn' | 'account' | 'peopleWorkspace'>,
): LinkMessage {
  const chat = provider ? provider.chat : 'the chat';
  switch (outcome) {
    case 'Expired':
      return { title: 'Link request expired', detail: `This link request expired. Ask again in ${chat}.` };
    case 'OtherSession':
      return {
        title: 'Started somewhere else',
        detail: `This sign-in was started in another browser or by another Corfedo account. Open the link from ${chat} again here.`,
      };
    case 'IdentityMismatch':
      return {
        title: 'Different account',
        detail: `You signed in${provider ? ` to ${provider.signIn}` : ''} with a different account than the one that asked. Ask again in ${chat} from the account you want to link.`,
      };
    case 'NotMember':
      return { title: 'Not a member', detail: 'You are no longer a member of this workspace, so no account was linked.' };
    case 'AlreadyLinked':
      return {
        title: 'Already linked',
        detail: provider
          ? `This ${provider.account}, or your Corfedo account, is already linked in this ${provider.peopleWorkspace}.`
          : 'This account, or your Corfedo account, is already linked here.',
      };
    case 'ProviderUnavailable':
      return {
        title: 'Linking unavailable',
        detail: `Linking ${provider ? provider.account + 's' : 'accounts'} is not available right now. Try again later.`,
      };
  }
}

/** The provider's callback parameters: the attempt (state) with its code, or the provider's refusal. */
export type LinkCallback = { kind: 'complete'; attemptId: string; code: string } | { kind: 'cancelled' } | { kind: 'invalid' };

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function linkCallback(search: Record<string, unknown>): LinkCallback {
  const text = (key: string) => (typeof search[key] === 'string' ? (search[key] as string) : undefined);
  if (text('error')) return { kind: 'cancelled' };
  const state = text('state'),
    code = text('code');
  return state && uuid.test(state) && code ? { kind: 'complete', attemptId: state.toLowerCase(), code } : { kind: 'invalid' };
}
