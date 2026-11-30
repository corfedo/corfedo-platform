import { Fragment, forwardRef, type ButtonHTMLAttributes } from 'react';
import { FileCodeIcon, FolderGit2Icon, FolderIcon, ShieldAlertIcon } from 'lucide-react';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';

const fileName = (path: string) => path.slice(path.lastIndexOf('/') + 1);
export const lineRange = ([first, last]: [number, number]) => (first === last ? `${first}` : `${first}–${last}`);

/** Path typography for a code location: repository and directories muted, file name in the foreground, then the line range. */
export function SourcePath({
  repository,
  path,
  lines,
  className,
}: {
  repository?: string;
  path: string;
  lines?: [number, number];
  className?: string;
}) {
  const directory = path.slice(0, path.lastIndexOf('/') + 1);
  return (
    <span className={cn('min-w-0 truncate font-mono text-code', className)}>
      <span className="text-muted-foreground">
        {repository && `${repository} / `}
        {directory}
      </span>
      {fileName(path)}
      {lines && `:${lineRange(lines)}`}
    </span>
  );
}

/**
 * A path shortened in the middle when it does not fit: the directories give way before the file name and the lines. The full path shows
 * on hover.
 */
export function ShortPath({ path, lines, className }: { path: string; lines?: [number, number]; className?: string }) {
  const directory = path.slice(0, path.lastIndexOf('/') + 1);
  const end = `${fileName(path)}${lines ? `:${lineRange(lines)}` : ''}`;
  return (
    <span title={path} className={cn('flex min-w-0 font-mono text-code', className)}>
      <span className="min-w-0 truncate text-muted-foreground">{directory}</span>
      <span className="max-w-full shrink-0 truncate">{end}</span>
    </span>
  );
}

const chip = cn(
  'mx-0.5 -my-1 inline-flex h-6 max-w-full items-center gap-1 rounded-sm bg-evidence px-1.5 align-middle text-xs',
  'text-evidence-foreground transition-colors duration-150 ease-out hover:bg-evidence/70 focus-visible:outline-offset-1',
  'aria-pressed:ring-1 aria-pressed:ring-evidence-foreground pointer-coarse:h-8',
);

/**
 * An inline citation of a file: the file name, with the repository, path and the cited lines on hover and focus; opens the file in the
 * preview panel. A finding or an advisory shows its label and opens its page.
 */
export const EvidenceChip = forwardRef<
  HTMLButtonElement,
  ButtonHTMLAttributes<HTMLButtonElement> & {
    /**
     * A file (the default) shows its name, a directory its last segment and a repository its name without the owner. A finding and an
     * advisory show the path as their label, such as "Finding 193" or the advisory ID.
     */
    kind?: 'file' | 'directory' | 'repository' | 'finding' | 'advisory';
    repository: string;
    path: string;
    lines?: [number, number][];
    active?: boolean;
  }
>(({ kind = 'file', repository, path, lines = [], active, className, ...button }, ref) => {
  const place =
    kind === 'repository' || kind === 'advisory'
      ? kind === 'advisory'
        ? path
        : repository
      : kind === 'finding'
        ? `${repository} / ${path}`
        : `${repository} / ${path}${kind === 'directory' ? '/' : ''}${lines.length > 0 ? `:${lines.map(lineRange).join(', ')}` : ''}`;
  const Icon =
    kind === 'file' ? FileCodeIcon : kind === 'directory' ? FolderIcon : kind === 'repository' ? FolderGit2Icon : ShieldAlertIcon;
  // The place is extra to the visible name and the label, so the tooltip waits for the pointer to rest; scrolling past chips shows none.
  return (
    <Tooltip delayDuration={600}>
      <TooltipTrigger asChild>
        <button ref={ref} type="button" {...button} aria-pressed={active} aria-label={place} className={cn(chip, 'font-mono', className)}>
          <Icon className="size-3.5 shrink-0" aria-hidden="true" />
          <span className="truncate">
            {kind === 'repository'
              ? fileName(repository)
              : kind === 'directory'
                ? `${fileName(path)}/`
                : kind === 'finding' || kind === 'advisory'
                  ? path
                  : fileName(path)}
          </span>
        </button>
      </TooltipTrigger>
      <TooltipContent className="max-w-[min(40rem,calc(100vw-2rem))] font-mono text-wrap wrap-anywhere">
        {/* Long places wrap after a slash; a single segment wider than the tooltip breaks anywhere. */}
        {place.split(/(?<=\/)/).map((part, index) => (
          <Fragment key={index}>
            {part}
            <wbr />
          </Fragment>
        ))}
      </TooltipContent>
    </Tooltip>
  );
});
EvidenceChip.displayName = 'EvidenceChip';
