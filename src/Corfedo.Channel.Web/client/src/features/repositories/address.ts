/**
 * Readable repository addresses. A repository page's URL names the
 * repository by `owner/name`, or by its canonical name `host/owner/name`, and its tab follows a `-` segment:
 * `/repositories/acme/api`, `/repositories/acme/api/-/code/src/main.rs`. A first segment of digits is a repository ID, a permalink that the
 * page replaces with the readable address.
 *
 * Inside the router a repository page has one `repository` param holding the whole name, so the tab routes stay ordinary child routes:
 * `/repositories/acme%2Fapi/code/src/main.rs`. `repositoryRewrite` converts between the two forms.
 */

import type { BrowserRepository } from '../../api/generated';
import { canonicalName } from './model';

const prefix = '/repositories/';
const separator = '-';
const digits = /^\d+$/;

/**
 * The `repository` param of a repository's page: its last two name segments, `owner/name`. The canonical name is used when the short form
 * would start with digits and read as an ID, and the ID when a name segment is `-` and the address could not hold it.
 */
export function repositoryParam(repository: { repositoryId: string; name: string }) {
  const segments = repository.name.split('/');
  if (segments.includes(separator)) return repository.repositoryId;
  const short = segments.slice(-2);
  if (!digits.test(short[0])) return short.join('/');
  return digits.test(segments[0]) ? repository.repositoryId : repository.name;
}

/** The `repository` param of a repository a page loaded. */
export const repositoryParamOf = (repository: BrowserRepository) =>
  repositoryParam({ repositoryId: repository.repositoryId, name: canonicalName(repository.forgeOrigin, repository.name) });

/** The repository ID a `repository` param holds, when it is an ID permalink. */
export const repositoryIdParam = (param: string) => (digits.test(param) ? param : undefined);

const decoded = (segment: string) => {
  try {
    return decodeURIComponent(segment);
  } catch {
    return segment;
  }
};
// A name segment as the address shows it: escaped, with the port's colon kept readable.
const encoded = (segment: string) => encodeURIComponent(segment).replace(/%3A/gi, ':');

/** The router's path for a readable address: the name in one segment, then the tab path. Other paths are returned as they are. */
export function internalPath(pathname: string) {
  if (!pathname.startsWith(prefix) || pathname.length === prefix.length) return pathname;
  const segments = pathname.slice(prefix.length).split('/');
  // An ID is one segment; the tab may follow it with or without the separator.
  let end = digits.test(segments[0]) ? 1 : segments.indexOf(separator, 1);
  if (end < 0) end = segments.length;
  const name = segments
    .slice(0, end)
    .filter((segment) => segment !== '')
    .map(decoded)
    .join('/');
  const rest = segments.slice(segments[end] === separator ? end + 1 : end);
  return prefix + encodeURIComponent(name) + (rest.length ? '/' + rest.join('/') : '');
}

/** The readable address of a router path: the name's segments, then `-` and the tab path when a tab is open. */
export function publicPath(pathname: string) {
  if (!pathname.startsWith(prefix) || pathname.length === prefix.length) return pathname;
  const [name, ...rest] = pathname.slice(prefix.length).split('/');
  const segments = decoded(name).split('/').map(encoded).join('/');
  const tab = rest.filter((segment, index) => segment !== '' || index < rest.length - 1);
  return prefix + segments + (tab.length ? `/${separator}/` + tab.join('/') : '');
}

const rewritten = (url: URL, convert: (pathname: string) => string) => {
  const pathname = convert(url.pathname);
  if (pathname === url.pathname) return undefined;
  const next = new URL(url.href);
  next.pathname = pathname;
  return next;
};

/** The router's rewrite between readable addresses and its internal paths. */
export const repositoryRewrite = {
  input: ({ url }: { url: URL }) => rewritten(url, internalPath),
  output: ({ url }: { url: URL }) => rewritten(url, publicPath),
};
