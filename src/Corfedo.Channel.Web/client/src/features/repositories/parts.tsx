import { CircleCheckIcon, CircleSlashIcon, GitBranchIcon, LoaderCircleIcon, LockIcon } from 'lucide-react';
import type { BrowserRepositoryBuild, BrowserRepositoryStatus } from '../../api/generated';
import { BrandMark } from '../../components/corfedo/brand/BrandMark';
import { Badge } from '@/components/ui/badge';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';
import { providerMark, statusDescription, statusNote } from './model';

/**
 * Searchable, or Not searchable with an icon for the first index being prepared. Pointing at it says why and what happens to the next index;
 * the same note shows beside it with `note`, and on narrow screens always.
 */
export function StatusBadge({
  status,
  build,
  indexingEnabled,
  note,
}: {
  status: BrowserRepositoryStatus;
  build?: BrowserRepositoryBuild | null;
  indexingEnabled?: boolean;
  note?: boolean;
}) {
  const text = statusNote({ status, build, indexingEnabled });
  return (
    <span className="inline-flex flex-wrap items-center gap-x-1.5 gap-y-0.5 whitespace-nowrap">
      <Tooltip>
        <TooltipTrigger asChild>
          {status === 'Searchable' ? (
            <Badge variant="success">
              <CircleCheckIcon />
              Searchable
            </Badge>
          ) : (
            <Badge variant="outline">
              {status === 'Indexing' ? <LoaderCircleIcon className="motion-safe:animate-spin" /> : <CircleSlashIcon />}Not searchable
            </Badge>
          )}
        </TooltipTrigger>
        <TooltipContent className="max-w-72">{statusDescription({ status, build, indexingEnabled })}</TooltipContent>
      </Tooltip>
      {text && <span className={cn('text-xs text-muted-foreground', !note && 'md:hidden')}>{text}</span>}
    </span>
  );
}

/** The forge's logo, or a generic repository icon for providers without one. */
export function ForgeIcon({ provider, className }: { provider: string; className?: string }) {
  const mark = providerMark(provider);
  return mark ? (
    <BrandMark mark={mark} className={className} />
  ) : (
    <GitBranchIcon className={cn('shrink-0 text-foreground', className)} aria-hidden="true" />
  );
}

/** The actor may see the repository but not read its code. */
export function NoCodeAccess() {
  return (
    <p className="flex items-center gap-2 py-3 text-muted-foreground">
      <LockIcon className="size-4 shrink-0" aria-hidden="true" />
      You do not have access to this repository's code. Ask a workspace administrator to grant it.
    </p>
  );
}
