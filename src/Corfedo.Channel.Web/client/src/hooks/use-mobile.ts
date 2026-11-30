import * as React from 'react';

const MOBILE_BREAKPOINT = 768;
const DOCKED_BREAKPOINT = 1280;

function useMediaQuery(query: string) {
  const [matches, setMatches] = React.useState(false);

  React.useEffect(() => {
    const mql = window.matchMedia(query);
    const onChange = () => setMatches(mql.matches);
    mql.addEventListener('change', onChange);
    onChange();
    return () => mql.removeEventListener('change', onChange);
  }, [query]);

  return matches;
}

export function useIsMobile() {
  return useMediaQuery(`(max-width: ${MOBILE_BREAKPOINT - 1}px)`);
}

/** Between the mobile and docked breakpoints the sidebar is an icon rail that expands as an overlay. */
export function useIsOverlay() {
  return useMediaQuery(`(min-width: ${MOBILE_BREAKPOINT}px) and (max-width: ${DOCKED_BREAKPOINT - 1}px)`);
}
