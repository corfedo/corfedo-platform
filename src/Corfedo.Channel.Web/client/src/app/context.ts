import { createContext, useContext } from 'react';
import type { SecurityScope } from './security';
export const ScopeContext = createContext<SecurityScope | null>(null);
export function useSecurityScope() {
  const scope = useContext(ScopeContext);
  if (!scope) throw new Error('A browser security context is required.');
  return scope;
}
