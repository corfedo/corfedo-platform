import { useEffect, useState } from 'react';

/** The current time, advancing every `interval` milliseconds while one is given, so elapsed times move between refreshes. */
export function useNow(interval: number | undefined) {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!interval) return;
    setNow(Date.now());
    const timer = window.setInterval(() => setNow(Date.now()), interval);
    return () => window.clearInterval(timer);
  }, [interval]);
  return now;
}
