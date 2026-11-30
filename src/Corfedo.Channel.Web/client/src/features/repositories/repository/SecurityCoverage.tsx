import type { ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { CircleCheckIcon, TriangleAlertIcon } from 'lucide-react';
import type { BrowserRepository, BrowserRepositorySecurityCoverage } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { cn } from '@/lib/utils';
import { coverageGaps, ecosystemNames } from '../../security/model';
import { forbidden } from '../../security/data/queries';
import { securityCoverageQuery } from '../data/queries';
import { repositoryParamOf } from '../address';

const coverageText: Record<Exclude<BrowserRepositorySecurityCoverage['state'], 'Scanned' | 'ActionsOnly'>, string> = {
  Pending: 'Dependency analysis pending',
  Failed: 'Dependency analysis failed',
  NotChecked: 'No dependency could be checked',
  NoDependencyFiles: 'No dependency files detected',
  Disabled: 'Dependency analysis disabled',
  NotIndexed: 'Not analyzed until indexed',
};

// What a check without open or uncertain findings says: only workflow actions, or only the part that was checked, when that is all.
function cleanText(coverage: BrowserRepositorySecurityCoverage) {
  if (coverage.state === 'ActionsOnly') return 'Only workflow actions checked, none known to be vulnerable';
  return coverage.partial ? 'No known vulnerable dependencies among those checked' : 'No known vulnerable dependencies';
}

/**
 * The repository's security coverage, passed to `children` to place: the open and uncertain findings linking to the repository's Security
 * tab (as text with `link` false, on that tab), or the coverage state. Callers who cannot read security data get nothing.
 */
export function SecurityCoverage({
  repository,
  link = true,
  children,
}: {
  repository: BrowserRepository;
  link?: boolean;
  children: (content: ReactNode) => ReactNode;
}) {
  const scope = useSecurityScope();
  const coverage = useQuery(securityCoverageQuery(scope, repository.repositoryId));
  if (coverage.isError && forbidden(coverage.error)) return null;
  const value = coverage.data;
  const open = Number(value?.openFindings ?? 0),
    uncertain = Number(value?.uncertainFindings ?? 0);
  return children(
    !value ? (
      <span className="text-muted-foreground">{coverage.isError ? 'Unavailable' : 'Loading…'}</span>
    ) : value.state !== 'Scanned' && value.state !== 'ActionsOnly' ? (
      <span className="text-muted-foreground">{coverageText[value.state]}</span>
    ) : open + uncertain === 0 ? (
      <span className="inline-flex items-center gap-1.5">
        <CircleCheckIcon className="size-4 text-success" aria-hidden="true" />
        {cleanText(value)}
      </span>
    ) : (
      <span className="inline-flex flex-wrap items-center gap-x-1.5">
        <TriangleAlertIcon className={cn('size-4', open > 0 ? 'text-danger' : 'text-warning')} aria-hidden="true" />
        {open > 0 && (
          <FindingsLink repository={repositoryParamOf(repository)} state="open" link={link}>
            {count(open, 'open finding')}
          </FindingsLink>
        )}
        {open > 0 && uncertain > 0 && (
          <span aria-hidden="true" className="text-muted-foreground">
            ·
          </span>
        )}
        {uncertain > 0 && (
          <FindingsLink repository={repositoryParamOf(repository)} state="uncertain" link={link}>
            {count(uncertain, 'uncertain finding')}
          </FindingsLink>
        )}
        {value.state === 'ActionsOnly' && <span className="text-muted-foreground">in workflow actions, the only dependencies checked</span>}
      </span>
    ),
  );
}

/** What the repository's latest check did not cover, one line per ecosystem; nothing while the state is not from a current check. */
export function SecurityCoverageGaps({ repository }: { repository: BrowserRepository }) {
  const scope = useSecurityScope();
  const coverage = useQuery(securityCoverageQuery(scope, repository.repositoryId));
  const value = coverage.data;
  if (!value || !['Scanned', 'ActionsOnly', 'NotChecked'].includes(value.state)) return null;
  const gaps = coverageGaps(value.details);
  if (gaps.length === 0) return null;
  return (
    <div className="text-sm">
      <p className="text-muted-foreground">Not checked</p>
      <ul className="mt-1 grid gap-0.5">
        {gaps.map((gap) => (
          <li key={gap.ecosystem}>
            <span className="font-medium">{ecosystemNames[gap.ecosystem]}</span> <span className="text-muted-foreground">{gap.text}</span>
          </li>
        ))}
      </ul>
    </div>
  );
}

const count = (value: number, noun: string) => `${value.toLocaleString('en-US')} ${noun}${value === 1 ? '' : 's'}`;

/** The repository's Security tab, filtered to one state. */
function FindingsLink({
  repository,
  state,
  link,
  children,
}: {
  repository: string;
  state: 'open' | 'uncertain';
  link: boolean;
  children: ReactNode;
}) {
  if (!link) return <span>{children}</span>;
  return (
    <Link to="/repositories/$repository/security" params={{ repository }} search={{ state }} className="link">
      {children}
    </Link>
  );
}
