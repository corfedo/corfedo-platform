/**
 * Shared parts of the example workspace that the public demo build's Settings pages show. The example
 * client answers the Settings pages' reads with these typed fixtures. Fixture IDs are fixed; times are relative to the page load, so
 * "3 hours ago" stays true.
 */

/** The fictional company. The image build checks that the standard client does not contain its domain, which every fixture email uses. */
export const company = { name: 'Acme', domain: 'acme.example' };

/** Every example conversation ID starts with this, so the demo tells its conversations apart without loading them. */
export const exampleConversationPrefix = 'a0c0a300-';
/** Every example run ID starts with this, so a trace page tells the example workspace's runs apart without loading them. */
export const exampleRunPrefix = 'a0c0a400-';

let loaded: number | undefined;
/** The time `minutes` before the page load; negative values lie after it. */
export function ago(minutes: number): string {
  loaded ??= Date.now();
  return new Date(loaded - minutes * 60_000).toISOString();
}
export const hours = 60,
  days = 24 * 60;

/** A fixed example ID of one kind (`prefix`, eight hexadecimal digits). */
export function exampleId(prefix: string, n: number): string {
  return `${prefix}-0000-4000-8000-${n.toString(16).padStart(12, '0')}`;
}

/** Rows whose text contains the search text, ignoring case. */
export function matching<T>(rows: T[], q: string | undefined, text: (row: T) => string): T[] {
  const needle = q?.trim().toLowerCase();
  return needle ? rows.filter((row) => text(row).toLowerCase().includes(needle)) : rows;
}
