import type { ReactNode } from 'react';
import { ClockIcon } from 'lucide-react';
import { Badge } from '@/components/ui/badge';
import { cn } from '@/lib/utils';

/** Label for an option that exists in the product but has not been released. */
export function NotAvailableBadge({ className }: { className?: string }) {
  return (
    <Badge variant="outline" className={className}>
      <ClockIcon aria-hidden="true" />
      Not available yet
    </Badge>
  );
}

/**
 * Stands in place of a channel's, SDK's or skill's instructions until it is released, so content can be added later
 * without changing the page structure: the badge and one sentence.
 */
export function NotAvailableYet({ children, className }: { children?: ReactNode; className?: string }) {
  return (
    <div role="status" className={cn('grid justify-items-start gap-2', className)}>
      <NotAvailableBadge />
      {children && <p className="max-w-[75ch] text-muted-foreground">{children}</p>}
    </div>
  );
}
