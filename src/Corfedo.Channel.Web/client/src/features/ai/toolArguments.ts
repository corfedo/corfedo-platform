/*
 * Tool call arguments as people read them: a short form of a known tool's main arguments for a row or line. Arguments shortened for display
 * can end mid-JSON, so string fields are recovered up to the cut.
 */

export type ToolArguments = Record<string, unknown>;

/** The arguments object of recorded arguments; cut JSON yields its complete and cut string fields, anything else an empty object. */
export function parseArguments(text?: string | null): ToolArguments {
  if (!text) return {};
  try {
    const parsed: unknown = JSON.parse(text);
    return parsed && typeof parsed === 'object' && !Array.isArray(parsed) ? (parsed as ToolArguments) : {};
  } catch {
    const fields: ToolArguments = {};
    for (const [, name, value] of text.matchAll(/(?<!\\)"([a-z_]+)"\s*:\s*"((?:[^"\\]|\\.)*)/g)) {
      try {
        fields[name] = JSON.parse(`"${value.replace(/\\$/, '')}"`);
      } catch {
        fields[name] = value;
      }
    }
    return fields;
  }
}

/** A repository's name without its host and owner. */
export const shortName = (repository: string) => repository.replace(/\/+$/, '').split('/').at(-1) || repository;

/** Text in quotation marks, shortened to 60 characters. */
export const quoted = (text: string) => `“${text.length > 60 ? `${text.slice(0, 59)}…` : text}”`;

const text = (args: ToolArguments, name: string) =>
  typeof args[name] === 'string' && (args[name] as string).length > 0 ? (args[name] as string) : undefined;
const list = (args: ToolArguments, name: string) =>
  Array.isArray(args[name]) ? (args[name] as unknown[]).filter((x): x is string => typeof x === 'string') : [];

/**
 * A code search's query as the model wrote it, in the code search syntax, so it is shown as typed and never in added quotation marks,
 * and the repositories it searched by name ("in corfedo-platform").
 */
export function codeSearch(args: ToolArguments): { query: string; within?: string } | undefined {
  const query = text(args, 'query');
  const repositories = list(args, 'repositories').map(shortName);
  return query === undefined ? undefined : { query, within: repositories.length > 0 ? `in ${repositories.join(', ')}` : undefined };
}

/**
 * The short form of a known tool's arguments for a trace row: `repository/path` for a read, `repository/directory` for a listing, a code
 * search's query as typed with its repositories, a usage search's identifier, the quoted filter of other searches, a script's first line, a
 * conversation file's path and version, the task for a delegation; nothing for other tools.
 */
export function argumentSummary(name: string | null | undefined, args: ToolArguments): string | undefined {
  const repository = text(args, 'repository') && shortName(text(args, 'repository')!);
  const search = codeSearch(args);
  switch (name) {
    case 'read_file':
      return [repository, text(args, 'path')].filter(Boolean).join('/') || undefined;
    case 'list_tree':
      return [repository, text(args, 'directory')].filter(Boolean).join('/') || undefined;
    case 'search_code':
      return search && [search.query, search.within].filter(Boolean).join(' ');
    case 'find_usages':
      return text(args, 'name');
    case 'list_repositories':
      return text(args, 'query') && quoted(text(args, 'query')!);
    case 'list_dependencies':
      return [repository, text(args, 'query') && quoted(text(args, 'query')!)].filter(Boolean).join(' ') || undefined;
    case 'find_package':
      return text(args, 'package');
    case 'list_security_findings':
      return [repository, text(args, 'package'), text(args, 'advisory')].filter(Boolean).join(' ') || undefined;
    case 'get_security_finding':
      return repository && typeof args.finding === 'number' ? `${repository} finding ${args.finding}` : repository;
    case 'list_advisories':
      return [text(args, 'query') && quoted(text(args, 'query')!), text(args, 'package')].filter(Boolean).join(' ') || undefined;
    case 'get_advisory':
      return text(args, 'advisory');
    case 'run_script':
      return text(args, 'code')
        ?.split('\n')
        .map((x) => x.trim())
        .find(Boolean)
        ?.replace(/^(.{59}).+$/, '$1…');
    case 'files_list':
      return text(args, 'path');
    case 'files_read':
    case 'files_write':
    case 'files_edit':
    case 'return_artifact':
      return text(args, 'path') && (typeof args.version === 'number' ? `${text(args, 'path')} v${args.version}` : text(args, 'path'));
    case 'delegate':
      return text(args, 'task');
    default:
      return undefined;
  }
}

/** Arguments as indented JSON when they parse; shortened arguments, which do not, as recorded. */
export const readableArguments = (text: string) => {
  try {
    return JSON.stringify(JSON.parse(text), null, 2);
  } catch {
    return text;
  }
};
