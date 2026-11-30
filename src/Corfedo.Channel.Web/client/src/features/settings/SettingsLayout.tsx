import { Outlet, useMatches } from '@tanstack/react-router';
import { cn } from '@/lib/utils';

/**
 * The frame of every settings page; the sidebar switches to the settings sections while one is open. A page whose main content is a searchable or
 * paged list (a route with `list`) has the table width, so its columns keep their contents on one line.
 */
export function SettingsLayout() {
  const list = useMatches({ select: (matches) => matches.some((match) => match.staticData.list) });
  return (
    <div className={cn('mx-auto w-full px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6', list ? 'max-w-7xl' : 'max-w-5xl')}>
      <Outlet />
    </div>
  );
}
