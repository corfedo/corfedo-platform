/** The interface is in English, so dates and times use one English locale whatever the browser's language. */
const locale = 'en-US';

const relative = new Intl.RelativeTimeFormat(locale, { numeric: 'auto', style: 'short' });
/** Elapsed time in words: now, then minutes, hours or days ago. */
export function ago(iso: string, now = Date.now()) {
  const minutes = Math.round((Date.parse(iso) - now) / 60_000);
  if (minutes > -1) return 'now';
  if (minutes > -60) return relative.format(minutes, 'minute');
  if (minutes > -60 * 24) return relative.format(Math.round(minutes / 60), 'hour');
  return relative.format(Math.round(minutes / 60 / 24), 'day');
}

/** A calendar date, such as "Oct 19, 2026". */
export const formatDate = (value: string | Date) => new Date(value).toLocaleDateString(locale, { dateStyle: 'medium' });
/** A date and time, such as "Oct 19, 2026, 11:46 AM". */
export const formatDateTime = (value: string | Date) => new Date(value).toLocaleString(locale, { dateStyle: 'medium', timeStyle: 'short' });
