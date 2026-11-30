import { forwardRef, type AnchorHTMLAttributes, type ReactNode } from 'react';
import { createLink } from '@tanstack/react-router';
import { ChevronRightIcon } from 'lucide-react';
import { IconTile } from '../Primitives';
import { cn } from '@/lib/utils';

type TileProps = AnchorHTMLAttributes<HTMLAnchorElement> & { icon: ReactNode; title: string; line: ReactNode };

/**
 * A bordered tile that is one link to a destination: the icon (usually a brand mark) in an icon tile, the title with one muted line
 * beside it and a chevron. Tiles sit in a grid and have no selected state; they choose where to go, never a value.
 */
const Tile = forwardRef<HTMLAnchorElement, TileProps>(({ icon, title, line, className, ...anchor }, ref) => (
  <a
    ref={ref}
    {...anchor}
    className={cn(
      'group grid grid-cols-[auto_minmax(0,1fr)_auto] items-center gap-x-3 rounded-lg border bg-card py-3 pr-3.5 pl-3',
      'text-foreground no-underline transition-colors duration-150 ease-out hover:border-foreground/15 hover:bg-accent focus-visible:-outline-offset-2',
      className,
    )}
  >
    <IconTile>{icon}</IconTile>
    <span className="grid min-w-0 gap-0.5">
      <span className="font-medium">{title}</span>
      <span className="text-[0.8125rem] leading-5 text-muted-foreground">{line}</span>
    </span>
    <ChevronRightIcon
      aria-hidden="true"
      className={cn(
        'size-4 text-muted-foreground transition duration-150 ease-out group-hover:text-foreground',
        'motion-safe:group-hover:translate-x-0.5',
      )}
    />
  </a>
));
Tile.displayName = 'Tile';

/** A typed router link rendered as a tile: `<LinkTile to="/settings/sources/new/$option" params={…} icon title line />`. */
export const LinkTile = createLink(Tile);

/** The grid of link tiles: as many 18 rem columns as the grid's own width holds, which the sidebar and the settings list narrow. */
export const linkTileGrid = 'grid grid-cols-[repeat(auto-fill,minmax(min(18rem,100%),1fr))] gap-3';
