/*
 * Network allowlist entries as the server compares them: an IPv4 or IPv6 address, or a network in CIDR
 * notation, as a range of 128-bit values with IPv4 inside ::ffff:0:0/96. The server validates and normalizes every list; these checks only
 * warn before saving.
 */

type Range = { start: bigint; end: bigint };

export const maximumWorkspaceNetworks = 256;
export const maximumKeyNetworks = 32;

/** The entries of a text field: one per line, commas and spaces also separate them. */
export function networkEntries(text: string): string[] {
  return text.split(/[\s,]+/).filter(Boolean);
}

const mappedIpv4 = 0xffffn << 32n;

function ipv4(text: string): bigint | undefined {
  const parts = text.split('.');
  if (parts.length !== 4 || parts.some((part) => !/^(0|[1-9]\d{0,2})$/.test(part) || Number(part) > 255)) return undefined;
  return parts.reduce((value, part) => (value << 8n) | BigInt(part), 0n);
}

function ipv6(text: string): bigint | undefined {
  if (!/^[0-9a-fA-F:.]+$/.test(text) || text.split('::').length > 2) return undefined;
  let groups: string[] = [];
  const [head, tail] = text.split('::');
  const split = (part: string) => (part === '' ? [] : part.split(':'));
  const expand = (parts: string[]) => {
    const last = parts.at(-1);
    if (last?.includes('.')) {
      const embedded = ipv4(last);
      if (embedded === undefined) return undefined;
      return [...parts.slice(0, -1), ((embedded >> 16n) & 0xffffn).toString(16), (embedded & 0xffffn).toString(16)];
    }
    return parts;
  };
  const before = expand(split(head)),
    after = tail === undefined ? [] : expand(split(tail));
  if (!before || !after) return undefined;
  if (tail === undefined) groups = before;
  else {
    const missing = 8 - before.length - after.length;
    if (missing < 1) return undefined;
    groups = [...before, ...Array<string>(missing).fill('0'), ...after];
  }
  if (groups.length !== 8 || groups.some((group) => !/^[0-9a-fA-F]{1,4}$/.test(group))) return undefined;
  return groups.reduce((value, group) => (value << 16n) | BigInt(parseInt(group, 16)), 0n);
}

/** The 128-bit value of an address; IPv4 and IPv4-mapped IPv6 addresses compare equal. */
function address(text: string): { value: bigint; bits: number } | undefined {
  const v4 = ipv4(text);
  if (v4 !== undefined) return { value: mappedIpv4 | v4, bits: 32 };
  const v6 = ipv6(text);
  return v6 === undefined ? undefined : { value: v6, bits: 128 };
}

/** The range of an entry, or undefined when it is not an address or a network. */
export function networkRange(entry: string): Range | undefined {
  const [text, prefix, extra] = entry.split('/');
  if (extra !== undefined) return undefined;
  const parsed = address(text);
  if (!parsed) return undefined;
  const length = prefix === undefined ? parsed.bits : /^\d{1,3}$/.test(prefix) ? Number(prefix) : NaN;
  if (!(length >= 1 && length <= parsed.bits)) return undefined;
  const size = 1n << BigInt(parsed.bits - length);
  const start = parsed.value - (parsed.value % size);
  return { start, end: start + size - 1n };
}

/**
 * Whether an entry is an address or a network without host bits, as the server accepts it. IPv6 entries may not overlap ::ffff:0:0/96,
 * where IPv4 entries are compared.
 */
export function validNetwork(entry: string): boolean {
  const range = networkRange(entry);
  const parsed = address(entry.split('/')[0]);
  if (!range || !parsed || range.start !== parsed.value) return false;
  return parsed.bits === 32 || range.end < mappedIpv4 || range.start > (mappedIpv4 | 0xffffffffn);
}

/** Whether a list admits an address; undefined when an entry or the address cannot be read. */
export function listAdmits(entries: readonly string[], text: string): boolean | undefined {
  const parsed = address(text);
  const ranges = entries.map(networkRange);
  if (!parsed || ranges.some((range) => !range)) return undefined;
  return ranges.some((range) => range!.start <= parsed.value && parsed.value <= range!.end);
}

/** Whether two lists share an address; undefined when an entry cannot be read. */
export function listsOverlap(first: readonly string[], second: readonly string[]): boolean | undefined {
  const a = first.map(networkRange),
    b = second.map(networkRange);
  if ([...a, ...b].some((range) => !range)) return undefined;
  return a.some((x) => b.some((y) => x!.start <= y!.end && y!.start <= x!.end));
}
