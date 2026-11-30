import { describe, expect, it } from 'vitest';
import { listAdmits, listsOverlap, networkEntries, networkRange, validNetwork } from './networks';

describe('network entries', () => {
  it('splits lines, commas and spaces', () =>
    expect(networkEntries(' 10.0.0.0/8\n2001:db8::/32 ,\n\n203.0.113.9 ')).toEqual(['10.0.0.0/8', '2001:db8::/32', '203.0.113.9']));

  it('accepts addresses and networks without host bits', () => {
    for (const entry of ['10.0.0.0/8', '203.0.113.9', '2001:db8::/32', '::1', 'fe80::1:2:3:4/128'])
      expect(validNetwork(entry), entry).toBe(true);
    for (const entry of [
      '10.0.0.1/8',
      '10',
      '10.1',
      '0.0.0.0/0',
      '256.0.0.1',
      '010.0.0.1',
      '2001:db8::1/32',
      '1::2::3',
      'host.example',
      '10.0.0.0/33',
      '10.0.0.0/8/1',
      '::ffff:10.0.0.0/104',
      '::/1',
    ])
      expect(validNetwork(entry), entry).toBe(false);
  });

  it('compares IPv4 with IPv4-mapped IPv6 addresses', () => {
    expect(listAdmits(['10.0.0.0/8'], '::ffff:10.1.2.3')).toBe(true);
    expect(listAdmits(['10.0.0.0/8'], '10.255.255.255')).toBe(true);
    expect(listAdmits(['10.0.0.0/8'], '11.0.0.0')).toBe(false);
    expect(listAdmits(['2001:db8::/32'], '2001:db8:ffff::1')).toBe(true);
    expect(listAdmits(['not a network'], '10.0.0.1')).toBeUndefined();
    expect(networkRange('203.0.113.9')).toEqual(networkRange('::ffff:203.0.113.9/128'));
  });

  it('finds shared addresses between lists', () => {
    expect(listsOverlap(['10.0.0.0/8'], ['10.20.0.0/16'])).toBe(true);
    expect(listsOverlap(['10.0.0.0/8'], ['192.168.1.0/24'])).toBe(false);
    expect(listsOverlap(['10.0.0.0/8', '2001:db8::/32'], ['2001:db8:1::/48'])).toBe(true);
    expect(listsOverlap(['10.0.0.0/8'], ['bad'])).toBeUndefined();
  });
});
