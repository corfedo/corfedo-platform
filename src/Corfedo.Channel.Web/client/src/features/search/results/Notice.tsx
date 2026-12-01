import { InfoIcon, RotateCwIcon, TriangleAlertIcon } from 'lucide-react';
import { ignoredFields, type SearchPage } from '../model';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';

export type NoticeContent = { tone: 'warning' | 'info'; text: string; action?: { label: string; run: () => void } };

// The name without the forge host, as the page shows repositories.
const shortest = (canonical: string) => canonical.slice(canonical.lastIndexOf('/') + 1);
const names = (values: string[]) =>
  values.length <= 3 ? values.join(', ') : `${values.slice(0, 3).join(', ')} and ${values.length - 3} more`;
const joined = (texts: string[]) => (texts.length === 1 ? texts[0] : `${texts.slice(0, -1).join(', ')} and ${texts[texts.length - 1]}`);
// Filters as typed, the last two joined by "and".
const filterList = (values: string[]) => (values.length <= 3 ? joined(values) : names(values));
const quoted = (values: string[]) => joined(values.map((value) => `"${value}"`));

/** No repository in scope could be searched; the empty results then state why, so the page does not repeat it elsewhere. */
export const nothingSearched = (page: SearchPage) => page.coverage.total - page.coverage.unavailable === 0;

/**
 * The one callout the results state at a time, by precedence: a restarted page, partial
 * results, unavailable repositories when others were searched, truncated output, ignored scope selections, then texts that were not searched. Repositories in scope that are not indexed,
 * analyzed or scanned are the toolbar's coverage item instead.
 */
export function pageNotice(page: SearchPage | undefined, restarted: boolean, retry: () => void): NoticeContent | undefined {
  if (restarted) return { tone: 'info', text: 'Results changed since that page was loaded, so they start from the first page.' };
  if (!page) return undefined;
  const reasons = page.execution?.partialReasons ?? [];
  if (reasons.includes('Deadline') && !nothingSearched(page))
    return {
      tone: 'warning',
      text: 'Search stopped at the time limit. Results may be incomplete.',
      action: { label: 'Retry', run: retry },
    };
  if (reasons.includes('WorkLimit'))
    return {
      tone: 'warning',
      text: 'Search reached its work limit. Add a literal term, such as a function or type name, or narrow the scope.',
    };
  const unavailable = page.repositories
    .filter((repository) => repository.state === 'Unavailable' && repository.failure !== 'NotIndexed')
    .map((repository) => repository.repository);
  if (unavailable.length && !nothingSearched(page))
    return {
      tone: 'warning',
      action: { label: 'Try again', run: retry },
      text: `${unavailable.length === 1 ? '1 repository' : `${unavailable.length} repositories`} could not be searched: ${names(unavailable.map(shortest))}. Results may be incomplete.`,
    };
  if (page.outputTruncated)
    return { tone: 'info', text: 'Showing the first part of the results. Narrow the query or scope to see the rest.' };
  const ignored = page.scope?.ignored ?? [];
  if (ignored.length) {
    // An include filter that matches nothing leaves nothing to search, so the two kinds get their own sentences.
    const filters = (excluded: boolean) =>
      ignored
        .filter((entry) => entry.excluded === excluded)
        .map((entry) => `${excluded ? '-' : ''}${ignoredFields[entry.kind]}:${entry.value ?? ''}`);
    const included = filters(false);
    const excluded = filters(true);
    return {
      tone: 'warning',
      text: [
        included.length && `${filterList(included)} ${included.length === 1 ? 'matches' : 'match'} no repository you can access.`,
        excluded.length &&
          `${filterList(excluded)} ${
            excluded.length === 1
              ? 'matches no repository you can access, so it leaves'
              : 'match no repository you can access, so they leave'
          } nothing out.`,
      ]
        .filter(Boolean)
        .join(' '),
    };
  }
  const unsearched = page.unsearchedTexts;
  if (unsearched.length)
    return {
      tone: 'info',
      text:
        unsearched.length === 1
          ? `${quoted(unsearched)} was not searched because it has only short or common words. Put it in quotes to match it exactly.`
          : `${quoted(unsearched)} were not searched because they have only short or common words. Put them in quotes to match them exactly.`,
    };
  return undefined;
}

/** A one-line callout with a status icon, the reason and at most one action. */
export function Notice({ notice, className }: { notice: NoticeContent; className?: string }) {
  const Icon = notice.tone === 'warning' ? TriangleAlertIcon : InfoIcon;
  return (
    <div
      role="status"
      className={cn(
        'flex min-h-9 items-center gap-2 rounded-lg px-3 py-1.5',
        notice.tone === 'warning' ? 'bg-warning-container text-warning' : 'bg-info-container text-info',
        className,
      )}
    >
      <Icon className="size-4 shrink-0" aria-hidden="true" />
      <p className="min-w-0 flex-1 text-foreground">{notice.text}</p>
      {notice.action && (
        <Button variant="ghost" size="sm" className="text-current" onClick={notice.action.run}>
          <RotateCwIcon />
          {notice.action.label}
        </Button>
      )}
    </div>
  );
}
