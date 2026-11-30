import { forwardRef, type ButtonHTMLAttributes } from 'react';
import { DownloadIcon, FileBracesIcon, FileCodeIcon, FileIcon, FileSpreadsheetIcon, FileTextIcon, SparklesIcon } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';

export type Artifact = { id: string; name: string; type: string; size: string; href: string; download: string };

const icons: Record<string, typeof FileIcon> = {
  Markdown: FileTextIcon,
  Text: FileTextIcon,
  PDF: FileTextIcon,
  CSV: FileSpreadsheetIcon,
  JSON: FileBracesIcon,
  HTML: FileCodeIcon,
};

export const artifactIcon = (artifact: Pick<Artifact, 'type'>) => icons[artifact.type] ?? FileIcon;

/**
 * An artifact a run returned: type icon, name, type and size, with a download action on the right. The card opens the artifact in the preview
 * when `onOpen` is given.
 */
export function ArtifactCard({
  artifact,
  active,
  onOpen,
  className,
}: {
  artifact: Artifact;
  active?: boolean;
  onOpen?: () => void;
  className?: string;
}) {
  const Icon = artifactIcon(artifact);
  const details = (
    <>
      <span className="grid size-9 shrink-0 place-items-center rounded-md bg-muted text-muted-foreground">
        <Icon className="size-4.5" aria-hidden="true" />
      </span>
      <span className="grid min-w-0 flex-1">
        <span className="truncate font-medium">{artifact.name}</span>
        <span className="truncate text-xs text-muted-foreground tabular">
          {artifact.type} · {artifact.size}
        </span>
      </span>
    </>
  );
  return (
    <div
      className={cn(
        'relative flex w-full max-w-120 items-center gap-1 rounded-lg border bg-card py-1.5 pr-2 pl-1.5 text-sm leading-5',
        // Hover and selection tint the card surface rather than replacing it, so the card stays distinct from the canvas.
        'has-[button[data-open]:hover]:[background-image:linear-gradient(var(--accent),var(--accent))]',
        'has-[button[aria-pressed=true]]:[background-image:linear-gradient(var(--selected),var(--selected))]',
        'has-[button[data-open]:focus-visible]:outline-2 has-[button[data-open]:focus-visible]:outline-offset-2 has-[button[data-open]:focus-visible]:outline-ring',
        className,
      )}
    >
      {/* The open button covers the whole card; Download sits above it. */}
      {onOpen ? (
        <button
          type="button"
          data-open
          aria-pressed={active}
          aria-label={`Open ${artifact.name}`}
          onClick={onOpen}
          className="flex min-w-0 flex-1 items-center gap-3 p-1 text-left outline-none after:absolute after:inset-0 after:rounded-[inherit]"
        >
          {details}
        </button>
      ) : (
        <span className="flex min-w-0 flex-1 items-center gap-3 p-1">{details}</span>
      )}
      <Tooltip>
        <TooltipTrigger asChild>
          <Button asChild variant="ghost" size="icon-sm" className="relative text-muted-foreground">
            <a href={artifact.href} download={artifact.download} aria-label={`Download ${artifact.name}`}>
              <DownloadIcon />
            </a>
          </Button>
        </TooltipTrigger>
        <TooltipContent>Download</TooltipContent>
      </Tooltip>
    </div>
  );
}

/** An inline reference to an artifact of the thread: a neutral outlined chip with its name; opens the preview. */
export const ArtifactChip = forwardRef<
  HTMLButtonElement,
  ButtonHTMLAttributes<HTMLButtonElement> & { artifact: Artifact; active?: boolean }
>(({ artifact, active, className, ...button }, ref) => (
  <button
    ref={ref}
    type="button"
    {...button}
    aria-pressed={active}
    aria-label={`Open ${artifact.name}`}
    className={cn(
      'mx-0.5 inline-flex h-6 max-w-full items-center gap-1 rounded-sm border bg-card px-1.5 align-[-0.3em] text-xs',
      'hover:[background-image:linear-gradient(var(--accent),var(--accent))] aria-pressed:[background-image:linear-gradient(var(--selected),var(--selected))]',
      'focus-visible:outline-offset-1 pointer-coarse:h-8',
      className,
    )}
  >
    <SparklesIcon className="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
    <span className="truncate">{artifact.name}</span>
  </button>
));
ArtifactChip.displayName = 'ArtifactChip';
