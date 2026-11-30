import { cn } from '@/lib/utils';

/** The Corfedo Forge C mark (corfedo-assets/branding logos and favicons) as a single-color icon in the current text color. */
export function CorfedoMark({ className }: { className?: string }) {
  return (
    <svg viewBox="6 14 44 36" fill="currentColor" aria-hidden="true" className={cn('shrink-0', className)}>
      <path d="M50 14H24C14.1 14 6 22.1 6 32s8.1 18 18 18h26v-8H24c-5.5 0-10-4.5-10-10s4.5-10 10-10h18l8-8Z" />
    </svg>
  );
}
