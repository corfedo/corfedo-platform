import { forwardRef, type AnchorHTMLAttributes, type ReactNode } from 'react';
import { createLink } from '@tanstack/react-router';
import { useQuery } from '@tanstack/react-query';
import { useSecurityScope } from '../../../app/context';
import { tenantQuery } from '../../access/queries';
import { summaryQuery } from '../../repositories/data/queries';
import { reach } from '../../repositories/model';
import { historyQuery } from '../../search/data/queries';
import { criticalCountQuery } from '../../security/data/queries';
import { cn } from '@/lib/utils';

type ChipProps = AnchorHTMLAttributes<HTMLAnchorElement> & { label: string; figure: ReactNode };

/** A muted chip that is one link: a label and one figure. */
const Chip = forwardRef<HTMLAnchorElement, ChipProps>(({ label, figure, className, ...anchor }, ref) => (
  <a
    ref={ref}
    {...anchor}
    className={cn(
      'flex h-8 min-w-0 items-center gap-1.5 rounded-full border px-3 text-sm text-muted-foreground no-underline',
      'transition-colors duration-150 ease-out hover:bg-accent hover:text-foreground focus-visible:-outline-offset-2 pointer-coarse:h-10',
      className,
    )}
  >
    <span className="shrink-0">{label}</span>
    <span className="min-w-0 truncate text-foreground">{figure}</span>
  </a>
));
Chip.displayName = 'Chip';
const JumpChip = createLink(Chip);

/**
 * The landing's jump row: searchable repositories, open critical findings for actors with
 * security read when there are any or while the figures are being prepared, and the last search. Each chip is absent while it has
 * nothing to show; the row keeps its height so the centered composer does not move when chips arrive.
 */
export function JumpRow() {
  const scope = useSecurityScope();
  const summary = useQuery(summaryQuery(scope)).data;
  const securityReadable = useQuery(tenantQuery(scope)).data?.repositoryPermissions.includes('SecurityRead') ?? false;
  const count = useQuery({ ...criticalCountQuery(scope), enabled: securityReadable }).data;
  const critical = Number(count?.openFindings ?? 0);
  const last = useQuery(historyQuery(scope)).data?.[0];
  const repositories = summary && reach(summary);
  return (
    <nav aria-label="Jump to" className="flex min-h-8 flex-wrap justify-center gap-2 pointer-coarse:min-h-10">
      {repositories && repositories.total > 0 && (
        <JumpChip
          to="/repositories"
          label="Repositories"
          figure={
            <span className="tabular">
              {repositories.searchable.toLocaleString('en-US')} / {repositories.total.toLocaleString('en-US')} searchable
            </span>
          }
        />
      )}
      {securityReadable && (count?.preparing || critical > 0) && (
        <JumpChip
          to="/security/findings"
          search={{ severity: 'critical' }}
          label="Security"
          figure={
            count?.preparing ? (
              'figures being prepared'
            ) : (
              <span className="text-danger tabular">{critical.toLocaleString('en-US')} critical</span>
            )
          }
        />
      )}
      {last && (
        <JumpChip
          to="/search"
          search={{ q: last.query }}
          label="Last search"
          figure={<span className="font-mono text-code">{last.query}</span>}
          title={last.query}
          className="max-w-80"
        />
      )}
    </nav>
  );
}
