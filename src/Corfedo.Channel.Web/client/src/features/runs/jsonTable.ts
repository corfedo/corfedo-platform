/*
 * JSON stored in a trace (tool arguments, results, answers) as rows of a hierarchical table. Strings that hold a JSON object or array, as
 * tool results and subagent answers often do, are parsed and shown as nested rows too.
 */

export type JsonValue = null | boolean | number | string | JsonValue[] | { [key: string]: JsonValue };

/** A row of the table: a value shown as text, or an object or array with its own rows. */
export type JsonRow =
  | { key: string; kind: 'string' | 'number' | 'boolean' | 'null'; text: string }
  | { key: string; kind: 'object' | 'array'; rows: JsonRow[] };

/** The object or array that `text` holds, or undefined when it holds anything else or does not parse. */
export function parseJsonContainer(text: string): JsonValue | undefined {
  const trimmed = text.trimStart();
  if (!trimmed.startsWith('{') && !trimmed.startsWith('[')) return undefined;
  try {
    return JSON.parse(text) as JsonValue;
  } catch {
    return undefined;
  }
}

/** The rows of an object's fields or an array's items, in order, expanding strings that hold JSON objects or arrays. */
export function jsonRows(value: JsonValue): JsonRow[] {
  const entries = Array.isArray(value)
    ? value.map((item, index) => [String(index), item] as const)
    : value !== null && typeof value === 'object'
      ? Object.entries(value)
      : [];
  return entries.map(([key, item]) => row(key, item));
}

function row(key: string, value: JsonValue): JsonRow {
  const nested = typeof value === 'string' ? parseJsonContainer(value) : undefined;
  if (nested !== undefined) return row(key, nested);
  if (value === null) return { key, kind: 'null', text: 'null' };
  if (Array.isArray(value)) return { key, kind: 'array', rows: jsonRows(value) };
  if (typeof value === 'object') return { key, kind: 'object', rows: jsonRows(value) };
  if (typeof value === 'string') return { key, kind: 'string', text: value };
  return { key, kind: typeof value as 'number' | 'boolean', text: String(value) };
}
