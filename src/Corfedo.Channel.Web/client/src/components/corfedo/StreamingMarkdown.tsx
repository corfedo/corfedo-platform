import { memo } from 'react';
import { Streamdown } from 'streamdown';
import { cn } from '@/lib/utils';
import {
  markdownClass,
  MarkdownBoundary,
  MarkdownStreaming,
  markdownUrlTransform,
  useMarkdownComponents,
  type MarkdownProps,
} from './Markdown';
import { markdownPlugins } from '@/lib/markdown/plugins';

// No rehype plugins: raw HTML is not parsed into elements and shows as literal text, as in completed Markdown.
const rehypePlugins: never[] = [];
const linkSafety = { enabled: false };
// Words fade in one after another at a steady pace; the queue of words not yet shown is never longer than `maxBacklogMs`.
const reveal = { animation: 'fadeIn', duration: 300, stagger: 10, maxBacklogMs: 600 } as const;
/** After the stream ends, the answer keeps revealing its queued words for this long before it completes. */
export const revealSettleMs = reveal.maxBacklogMs + reveal.duration;

/**
 * An assistant answer seen streaming: Streamdown in streaming mode with the component map and
 * root classes of {@link Markdown}, so it looks as completed Markdown does. Streamdown splits the text into blocks and re-renders only the
 * last one, and closes unterminated emphasis, links and fences while they stream. While `streaming`, diagrams show "Preparing diagram"
 * with their source and new words fade in at a steady pace that stays at most `reveal.maxBacklogMs` behind the stream; inline code fades
 * in with its first word, and code blocks and diagrams appear whole. When it completes, the same blocks stay mounted and diagrams render,
 * so the answer does not render again.
 */
export const StreamingMarkdown = memo(function StreamingMarkdown({ streaming = true, ...props }: MarkdownProps & { streaming?: boolean }) {
  const components = useMarkdownComponents(props);
  // `space-y-0` replaces the spacing of Streamdown's root, which the grid's gap provides.
  return (
    <MarkdownStreaming.Provider value={streaming}>
      <MarkdownBoundary text={props.text} className={markdownClass(props.size, props.className)}>
        <Streamdown
          mode="streaming"
          className={markdownClass(props.size, cn('space-y-0', props.className))}
          components={components}
          remarkPlugins={markdownPlugins}
          rehypePlugins={rehypePlugins}
          urlTransform={markdownUrlTransform}
          linkSafety={linkSafety}
          controls={false}
          animated={reveal}
          isAnimating={streaming}
        >
          {props.text}
        </Streamdown>
      </MarkdownBoundary>
    </MarkdownStreaming.Provider>
  );
});
