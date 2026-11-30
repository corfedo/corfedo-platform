import { forwardRef, type AnchorHTMLAttributes, type ReactNode } from 'react';
import { createLink } from '@tanstack/react-router';
import { ChevronRightIcon } from 'lucide-react';
import { cn } from '@/lib/utils';

/** A divided row list of destinations, each row one link with a name, an optional description and an optional status badge, stacked when the list is narrow. */
export function ChannelList({ label, children }: { label: string; children: ReactNode }) {
  return (
    <nav aria-label={label}>
      <ul className="@container surface-group divide-y divide-hairline overflow-hidden">{children}</ul>
    </nav>
  );
}

type ChannelRowProps = AnchorHTMLAttributes<HTMLAnchorElement> & {
  icon: ReactNode;
  name: string;
  description?: ReactNode;
  badge?: ReactNode;
};

const ChannelRow = forwardRef<HTMLAnchorElement, ChannelRowProps>(({ icon, name, description, badge, className, ...anchor }, ref) => (
  <li>
    <a
      ref={ref}
      {...anchor}
      className={cn(
        'flex min-h-14 items-center gap-3 px-4 py-2 text-foreground no-underline transition-colors duration-150 ease-out',
        'hover:bg-accent focus-visible:-outline-offset-2',
        className,
      )}
    >
      <span aria-hidden="true" className="flex shrink-0 text-muted-foreground [&_svg]:size-4">
        {icon}
      </span>
      <span className="flex min-w-0 flex-1 flex-wrap items-center gap-x-3 gap-y-0.5 @max-sm:flex-col @max-sm:items-start">
        <span className={cn('flex shrink-0 items-center gap-2 font-medium', description && 'w-24 @max-sm:w-auto')}>{name}</span>
        {description && <span className="min-w-0 flex-1 text-muted-foreground">{description}</span>}
      </span>
      {badge}
      <ChevronRightIcon aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
    </a>
  </li>
));
ChannelRow.displayName = 'ChannelRow';

/** A typed router link rendered as a channel row: `<ChannelLink to="/connect/cli" icon name description />`. */
export const ChannelLink = createLink(ChannelRow);
