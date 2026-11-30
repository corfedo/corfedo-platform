import { expect, it } from 'vitest';
import { groupSearch, isTenantSlug, memberSearch, oneOf } from './search';

it('keeps known member filters and discards untrusted search fields', () => {
  const group = '11111111-2222-3333-4444-555555555555';
  expect(
    memberSearch({
      q: ' ana ',
      role: 'administrator',
      status: 'not_provisioned',
      kind: 'service_accounts',
      group,
      cursor: 'bWVtYmVycw',
      actor: 'forged',
    }),
  ).toEqual({ q: 'ana', role: 'administrator', status: 'not_provisioned', kind: 'service_accounts', group, cursor: 'bWVtYmVycw' });
  expect(memberSearch({ q: '  ', role: 'toString', status: 'NotProvisioned', kind: {}, group: '//evil', cursor: 'a/b' })).toEqual({
    q: undefined,
    role: undefined,
    status: undefined,
    kind: undefined,
    group: undefined,
    cursor: undefined,
  });
  expect(memberSearch({ q: 'x'.repeat(300) }).q).toHaveLength(100);
});
it('keeps the group search and cursor and discards other fields', () => {
  expect(groupSearch({ q: ' eng ', cursor: 'Z3JvdXBz', group: 'forged' })).toEqual({ q: 'eng', cursor: 'Z3JvdXBz' });
  expect(groupSearch({ q: ' ', cursor: 'a/b' })).toEqual({ q: undefined, cursor: undefined });
});
it('accepts exactly the server slug format', () => {
  for (const value of ['ab', 'team', 'a1-b2', 'x'.repeat(40), '00']) expect(isTenantSlug(value)).toBe(true);
  for (const value of ['a', 'x'.repeat(41), 'Team', '-team', 'team-', 'a--b', 'te_am', '%2e%2e', '..', 'a b', ''])
    expect(isTenantSlug(value)).toBe(false);
});

it('keeps only known view values', () => {
  expect(oneOf(['claude-code', 'cursor'] as const, 'cursor')).toBe('cursor');
  expect(oneOf(['claude-code', 'cursor'] as const, 'vim')).toBeUndefined();
  expect(oneOf(['claude-code'] as const, 3)).toBeUndefined();
});
