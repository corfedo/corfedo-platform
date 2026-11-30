import type { BrowserSession } from '../../api/generated';

/** The signed-in person's label and avatar initials: the identity-provider name, then the email, then a generic label. */
export function accountIdentity(session: Pick<BrowserSession, 'displayName' | 'email'>): { label: string; initials: string } {
  const name = session.displayName?.trim();
  if (name) {
    const words = name.split(/\s+/);
    const initials = [words[0], words.length > 1 ? words[words.length - 1] : undefined]
      .map((word) => word && Array.from(word)[0])
      .join('')
      .toLocaleUpperCase();
    return { label: name, initials };
  }
  const email = session.email?.trim();
  if (email) return { label: email, initials: Array.from(email)[0].toLocaleUpperCase() };
  return { label: 'Your account', initials: 'Me' };
}
