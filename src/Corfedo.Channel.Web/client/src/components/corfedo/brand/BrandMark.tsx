import { cn } from '@/lib/utils';
import { marks, type MarkName } from './marks';

/**
 * A product or forge logo, always in the foreground color whatever the surrounding text color. Every use sits next to the
 * product's name, so the mark is hidden from assistive technology.
 */
export function BrandMark({ mark, className }: { mark: MarkName; className?: string }) {
  const { viewBox, path, ...shape } = marks[mark];
  const fillRule = 'fillRule' in shape ? shape.fillRule : undefined;
  return (
    <svg viewBox={viewBox} fill="currentColor" aria-hidden="true" focusable="false" className={cn('shrink-0 text-foreground', className)}>
      <path d={path} fillRule={fillRule} clipRule={fillRule} />
    </svg>
  );
}
