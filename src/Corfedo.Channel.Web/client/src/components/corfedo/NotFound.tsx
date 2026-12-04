import type { ReactNode } from 'react';
import { FileQuestionMarkIcon } from 'lucide-react';
import { IconTile, useDocumentTitle } from '../Primitives';
import { Button } from '@/components/ui/button';

/**
 * The page shown in place of a page or resource that does not exist or that the reader cannot see: a muted icon, the `h1`, one
 * sentence and one way on. It sits centred in the content panel, a little above its middle, inside whatever layout frames it, so
 * the sidebar and the workspace's navigation stay. `action` is a link, shown as the page's button.
 */
export function NotFound({ title, children, action }: { title: string; children: ReactNode; action: ReactNode }) {
  useDocumentTitle(title);
  return (
    <div className="mx-auto flex min-h-[80cqh] w-full max-w-md flex-col items-center justify-center gap-5 px-6 py-10 text-center max-sm:px-4">
      <IconTile>
        <FileQuestionMarkIcon className="text-muted-foreground" />
      </IconTile>
      <div className="grid gap-1.5">
        <h1 tabIndex={-1} className="text-2xl font-semibold tracking-[-0.01em] text-balance">
          {title}
        </h1>
        <p className="text-pretty text-muted-foreground">{children}</p>
      </div>
      <Button asChild>{action}</Button>
    </div>
  );
}
