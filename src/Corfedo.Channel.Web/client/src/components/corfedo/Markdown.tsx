import {
  Children,
  Component,
  createContext,
  isValidElement,
  memo,
  useContext,
  useEffect,
  useMemo,
  useRef,
  type CSSProperties,
  type ReactElement,
  type ReactNode,
} from 'react';
import { Fragment, jsx, jsxs } from 'react/jsx-runtime';
import type { Root } from 'hast';
import { toJsxRuntime, type Components as JsxComponents } from 'hast-util-to-jsx-runtime';
import ReactMarkdown, { defaultUrlTransform, type Components } from 'react-markdown';
import {
  ExternalLinkIcon,
  ImageIcon,
  InfoIcon,
  LightbulbIcon,
  MessageSquareWarningIcon,
  OctagonAlertIcon,
  TriangleAlertIcon,
  type LucideIcon,
} from 'lucide-react';
import { CodeSnippet } from './CodeSnippet';
import { MermaidDiagram, PreparingDiagram } from './MermaidDiagram';
import { LinesSkeleton, useReveal } from './Skeletons';
import { Loading } from '@/components/Primitives';
import { alertTypes, markdownPlugins, type AlertType } from '@/lib/markdown/plugins';
import { useRenderJob } from '@/lib/render-worker/useRenderJob';
import { cn } from '@/lib/utils';

/** Common fence labels mapped to the highlighter's language labels. */
const aliases: Record<string, string> = {
  cs: 'csharp',
  'c#': 'csharp',
  js: 'javascript',
  jsx: 'javascript',
  ts: 'typescript',
  tsx: 'typescript',
  sh: 'shell',
  bash: 'shell',
  zsh: 'shell',
  yml: 'yaml',
  py: 'python',
  rs: 'rust',
  md: 'markdown',
  kt: 'kotlin',
  rb: 'ruby',
};

const references = /^(cite|artifact):/;
// `cite:` and `artifact:` links reach the link renderer, which resolves them; everything else keeps the library's safe
// protocol filter, which empties `javascript:`, `data:`, `file:` and other schemes.
export const markdownUrlTransform = (url: string) => (references.test(url) ? url : defaultUrlTransform(url));

const alerts: Record<AlertType, { label: string; icon: LucideIcon; tone: string }> = {
  note: { label: 'Note', icon: InfoIcon, tone: 'border-info [&>p:first-child]:text-info' },
  tip: { label: 'Tip', icon: LightbulbIcon, tone: 'border-success [&>p:first-child]:text-success' },
  important: { label: 'Important', icon: MessageSquareWarningIcon, tone: 'border-foreground' },
  warning: { label: 'Warning', icon: TriangleAlertIcon, tone: 'border-warning [&>p:first-child]:text-warning' },
  caution: { label: 'Caution', icon: OctagonAlertIcon, tone: 'border-danger [&>p:first-child]:text-danger' },
};

const alignments: Record<string, string> = { left: 'text-left', center: 'text-center', right: 'text-right', justify: 'text-justify' };
/** The class of a block's HTML `align` attribute. */
const aligned = (props: object) => {
  const { align } = props as { align?: unknown };
  return typeof align === 'string' ? alignments[align.toLowerCase()] : undefined;
};
/** A block's props with its HTML `align` attribute as a class. */
function block<P extends { className?: string }>(props: P, className?: string) {
  const { align: _, ...rest } = props as P & { align?: unknown };
  return { ...rest, className: cn(className, rest.className, aligned(props)) || undefined };
}
const floats: Record<string, string> = { left: 'float-left mr-4', right: 'float-right ml-4' };

/** Whether content renders inside a link: an external image there is the link's label (a badge) and renders as a compact chip. */
export const MarkdownLinked = createContext(false);
const host = (href: string) => {
  try {
    return new URL(href).host;
  } catch {
    return undefined;
  }
};

export type MarkdownProps = {
  text: string;
  /** `base` for the conversation column, `sm` for the preview panel and settings. */
  size?: 'base' | 'sm';
  /**
   * Renders a `cite:` or `artifact:` link; links it cannot resolve render as their plain label. It is read when a link
   * renders and does not cause a re-render: references that change state (the open preview) subscribe to it themselves. `also` holds
   * the targets of citations of the same file merged into this one.
   */
  reference?: (href: string, also: string[]) => ReactNode | undefined;
  /** Allows `mailto:` links (advisory content). */
  mailto?: boolean;
  /** Offers "Ask Corfedo" on diagram nodes, with the diagram's title and the node's label. */
  onAsk?: (title: string, node: string) => void;
  /**
   * A stored document (README, repository Markdown file): headings get anchors prefixed `user-content-`, which `#` links
   * target, so they cannot collide with application IDs.
   */
  document?: boolean;
  /** The status a document shows, with the shape of its lines, while it is parsed. */
  loading?: string;
  /** Shows the document's loading state at once, continuing one already on screen. */
  loadingShown?: boolean;
  /** Renders a link without a scheme (a path relative to the document); without it, or when it returns undefined, the label is plain text. */
  relativeLink?: (href: string, children: ReactNode) => ReactNode | undefined;
  /** Renders an image; without it every image is a placeholder with its alt text. */
  image?: (src: string, alt: string, size: ImageSize) => ReactNode;
  className?: string;
};

/** The `width` and `height` attributes of an HTML image. */
export type ImageSize = { width?: string | number; height?: string | number };

type Animated = { 'data-sd-animate'?: boolean; style?: CSSProperties };
/**
 * The fade-in of the first word Streamdown reveals inside an element, or undefined when its first child is not an animated word.
 * Inline code takes it, so its background appears together with its text rather than before it.
 */
export function firstWordAnimation(children: ReactNode): Animated | undefined {
  const first = Children.toArray(children)[0];
  if (!isValidElement<Animated>(first) || !first.props['data-sd-animate']) return undefined;
  return { 'data-sd-animate': true, style: first.props.style };
}

const anchorPrefix = 'user-content-';
/** GitHub's heading anchor: lowercase, punctuation removed, spaces as hyphens. */
export const headingSlug = (text: string) =>
  text
    .trim()
    .toLowerCase()
    .replace(/[^\p{L}\p{N}\s_-]/gu, '')
    .replace(/\s/g, '-');
const textOf = (node: ReactNode): string =>
  typeof node === 'string' || typeof node === 'number'
    ? String(node)
    : Array.isArray(node)
      ? node.map(textOf).join('')
      : isValidElement(node)
        ? textOf((node.props as { children?: ReactNode }).children)
        : '';

/** The document's second-level headings outside code fences, with the anchors the renderer gives them. */
export function documentHeadings(text: string) {
  const seen = new Map<string, number>();
  let fence: string | undefined;
  const headings: { text: string; anchor: string }[] = [];
  for (const line of text.split('\n')) {
    const marker = /^\s{0,3}(`{3,}|~{3,})/.exec(line)?.[1];
    if (marker && (!fence || marker.startsWith(fence))) {
      fence = fence ? undefined : marker;
      continue;
    }
    const heading = !fence && /^ {0,3}## +(.+?)(?: +#+)? *$/.exec(line)?.[1];
    if (heading) {
      const plain = heading.replace(/[*_`]|\[([^\]]*)\]\([^)]*\)/g, (_, label) => label ?? '');
      headings.push({ text: plain, anchor: anchorPrefix + unique(seen, headingSlug(plain)) });
    }
  }
  return headings;
}
function unique(seen: Map<string, number>, slug: string) {
  const count = seen.get(slug) ?? 0;
  seen.set(slug, count + 1);
  return count === 0 ? slug : `${slug}-${count}`;
}

type ComponentOptions = Pick<MarkdownProps, 'text' | 'size' | 'reference' | 'mailto' | 'onAsk' | 'document' | 'relativeLink' | 'image'>;

/**
 * Whether the message is still streaming: inline code fades in with its first word and diagrams wait for completion. It is context rather
 * than an option of the component map, so a message that completes keeps its map and its rendered blocks.
 */
export const MarkdownStreaming = createContext(false);

function InlineCode({ children }: { children?: ReactNode }) {
  const streaming = useContext(MarkdownStreaming);
  return (
    <code {...(streaming ? firstWordAnimation(children) : undefined)} className="rounded-xs bg-muted px-1 py-0.5 font-mono text-code">
      {children}
    </code>
  );
}

function Alert({ type, children }: { type: AlertType; children?: ReactNode }) {
  const { label, icon: Icon, tone } = alerts[type];
  return (
    <div className={cn('grid gap-2 border-l-2 pl-4', tone)}>
      <p className="flex items-center gap-2 font-medium">
        <Icon className="size-4 shrink-0" aria-hidden="true" />
        {label}
      </p>
      {children}
    </div>
  );
}

type ImageProps = {
  src?: unknown;
  alt?: string;
  width?: string | number;
  height?: string | number;
  align?: unknown;
  render: MarkdownProps['image'];
};
function Picture({ src, alt, width, height, align, render }: ImageProps) {
  const linked = useContext(MarkdownLinked);
  const float = typeof align === 'string' ? floats[align.toLowerCase()] : undefined;
  const content =
    render && typeof src === 'string' && src ? (
      render(src, alt ?? '', { width, height })
    ) : (
      <span
        className={cn(
          'inline-flex w-fit items-center gap-1.5 rounded-sm border border-dashed px-2 py-0.5 text-xs text-muted-foreground',
          linked && 'align-middle',
        )}
      >
        <ImageIcon className="size-3.5" aria-hidden="true" />
        {alt || 'Image'}
      </span>
    );
  return float ? <span className={float}>{content}</span> : content;
}

const linked = (children: ReactNode) => <MarkdownLinked.Provider value>{children}</MarkdownLinked.Provider>;

function Fence({ children, onAsk }: { children?: ReactNode; onAsk?: MarkdownProps['onAsk'] }) {
  const streaming = useContext(MarkdownStreaming);
  const code = isValidElement(children) ? (children as ReactElement<{ className?: string; children?: ReactNode }>).props : undefined;
  // A `pre` from raw HTML without a single `code` child is preformatted text.
  if (!code) return <pre className="overflow-x-auto font-mono text-code whitespace-pre">{children}</pre>;
  const source = String(code.children ?? '').replace(/\n$/, '');
  const fence = /language-(\S+)/.exec(code.className ?? '')?.[1].toLowerCase();
  if (fence === 'mermaid')
    return streaming ? <PreparingDiagram source={source} /> : <MermaidDiagram title="Diagram" source={source} onAsk={onAsk} />;
  const language = fence && (aliases[fence] ?? fence);
  return <CodeSnippet code={source} language={language} title={language ?? 'text'} />;
}

/**
 * The component map of every Markdown surface, completed or streaming. It is stable for given options, so a re-render keeps rendered
 * blocks (diagrams, code) mounted; references, relative links and images are read when a block renders.
 */
export function useMarkdownComponents({
  text,
  size = 'base',
  reference,
  mailto,
  onAsk,
  document,
  relativeLink,
  image,
}: ComponentOptions): Components {
  const small = size === 'sm';
  const resolve = useRef(reference);
  resolve.current = reference;
  const relative = useRef(relativeLink);
  relative.current = relativeLink;
  const picture = useRef(image);
  picture.current = image;
  // Heading anchors for this text, keyed by the heading's source offset, so rendering a heading again keeps its anchor and repeated
  // headings number from the top of the document.
  const anchors = useMemo(() => ({ byOffset: new Map<number, string>(), seen: new Map<string, number>() }), [text]);
  const headingAnchors = useRef(anchors);
  headingAnchors.current = anchors;
  return useMemo((): Components => {
    const anchor = (children: ReactNode, node?: { position?: { start: { offset?: number } } }) => {
      if (!document) return undefined;
      const { byOffset, seen } = headingAnchors.current;
      const offset = node?.position?.start.offset;
      const known = offset === undefined ? undefined : byOffset.get(offset);
      if (known) return known;
      const value = anchorPrefix + unique(seen, headingSlug(textOf(children)));
      if (offset !== undefined) byOffset.set(offset, value);
      return value;
    };
    return {
      h1: ({ children, node, ...heading }) => (
        <h1 id={anchor(children, node)} className={cn('font-semibold', small ? 'text-base' : 'text-xl', aligned(heading))}>
          {children}
        </h1>
      ),
      // The footnotes' heading keeps its id, which footnote references name as their description.
      h2: ({ children, node, ...heading }) => (
        <h2
          id={heading.className === 'sr-only' ? heading.id : anchor(children, node)}
          className={cn('font-semibold', small ? 'text-base' : 'text-lg', aligned(heading))}
        >
          {children}
        </h2>
      ),
      h3: ({ children, node, ...heading }) => (
        <h3 id={anchor(children, node)} className={cn('font-semibold', small ? 'text-sm' : 'text-base', aligned(heading))}>
          {children}
        </h3>
      ),
      h4: ({ children, node, ...heading }) => (
        <h4 id={anchor(children, node)} className={cn('font-semibold', aligned(heading))}>
          {children}
        </h4>
      ),
      // Plain elements, also where Streamdown has styled defaults.
      h5: ({ node: _, ...props }) => <h5 {...block(props)} />,
      h6: ({ node: _, ...props }) => <h6 {...block(props)} />,
      p: ({ node: _, ...props }) => <p {...block(props)} />,
      div: ({ node: _, ...props }) => <div {...block(props, 'grid gap-4')} />,
      details: ({ children, open }) => (
        <details open={open} className="grid gap-2 [&>summary]:cursor-pointer [&>summary]:font-medium">
          {children}
        </details>
      ),
      kbd: ({ children }) => <kbd className="rounded-xs border px-1 font-mono text-code">{children}</kbd>,
      strong: ({ node: _, ...props }) => <strong {...props} />,
      sup: ({ node: _, ...props }) => <sup {...props} />,
      sub: ({ node: _, ...props }) => <sub {...props} />,
      thead: ({ node: _, ...props }) => <thead {...props} />,
      tbody: ({ node: _, ...props }) => <tbody {...props} />,
      tr: ({ node: _, ...props }) => <tr {...props} />,
      ul: ({ children, className: list }) => (
        <ul className={cn('grid gap-1 pl-6', list?.includes('contains-task-list') ? 'list-none pl-1' : 'list-disc')}>{children}</ul>
      ),
      ol: ({ children, start }) => (
        <ol start={start} className="grid list-decimal gap-1 pl-6">
          {children}
        </ol>
      ),
      li: ({ children, id }) => (
        <li id={id} className="pl-0.5 [&>ol]:mt-1 [&>p+p]:mt-2 [&>ul]:mt-1">
          {children}
        </li>
      ),
      input: ({ checked }) => <input type="checkbox" checked={checked} disabled className="mr-2 size-3.5 accent-primary align-[-0.15em]" />,
      blockquote: ({ children, ...quote }) => {
        const type = (quote as { 'data-alert'?: string })['data-alert'];
        return type && type in alerts ? (
          <Alert type={type as AlertType}>{children}</Alert>
        ) : (
          <blockquote className="border-l-2 pl-4 text-muted-foreground">{children}</blockquote>
        );
      },
      hr: () => <hr className="border-border" />,
      table: ({ children }) => (
        <div className="overflow-x-auto rounded-lg border">
          <table className="w-full border-collapse text-sm leading-5">{children}</table>
        </div>
      ),
      th: ({ children, style }) => (
        <th style={style} className="border-b bg-muted px-3 py-1.5 text-left font-medium">
          {children}
        </th>
      ),
      td: ({ children, style }) => (
        <td style={style} className="border-b px-3 py-1.5 align-top [tr:last-child_&]:border-b-0">
          {children}
        </td>
      ),
      code: ({ children }) => <InlineCode>{children}</InlineCode>,
      pre: ({ children }) => <Fence onAsk={onAsk}>{children}</Fence>,
      a: ({ href = '', children, ...link }) => {
        const also = (link as { 'data-also'?: string })['data-also'];
        if (references.test(href)) return resolve.current?.(href, also ? also.split(' ') : []) ?? <>{children}</>;
        // Footnote references and back references carry their own id (the back reference's target) and describe themselves by the footnotes' heading.
        if (href.startsWith('#'))
          return (
            <a
              href={document && !href.startsWith('#' + anchorPrefix) ? `#${anchorPrefix}${decodeURIComponent(href.slice(1))}` : href}
              id={link.id}
              aria-describedby={link['aria-describedby']}
              className="link"
            >
              {linked(children)}
            </a>
          );
        if (/^https?:/i.test(href))
          return (
            <a href={href} target="_blank" rel="noopener noreferrer nofollow" title={host(href)} className="link">
              {linked(children)}
              <ExternalLinkIcon className="ml-0.5 inline size-3 align-[-0.05em]" aria-hidden="true" />
            </a>
          );
        if (mailto && /^mailto:/i.test(href))
          return (
            <a href={href} className="link">
              {linked(children)}
            </a>
          );
        if (href && !/^[a-z][a-z0-9+.-]*:/i.test(href) && !href.startsWith('//'))
          return relative.current?.(href, linked(children)) ?? <>{children}</>;
        // A named anchor from raw HTML (`<a name>`, prefixed by the sanitizer) stays a target for `#` links.
        const name = (link as { name?: string }).name;
        if (!href && document && name) return <a id={name}>{children}</a>;
        return <>{children}</>;
      },
      img: ({ src, alt, width, height, ...image }) => (
        <Picture src={src} alt={alt} width={width} height={height} align={(image as { align?: unknown }).align} render={picture.current} />
      ),
      section: ({ children, className: section }) => (
        <section className={cn(section, 'border-t pt-3 text-sm text-muted-foreground')}>{children}</section>
      ),
    };
  }, [small, mailto, onAsk, document]);
}

/** The classes of a Markdown surface's root, shared by completed and streaming rendering so a completed answer keeps its layout. */
export const markdownClass = (size: MarkdownProps['size'], className?: string) =>
  cn('grid min-w-0 gap-4 wrap-break-word', size === 'sm' ? 'text-sm leading-6' : 'text-base leading-7', className);

/**
 * Completed Markdown: GitHub-flavored Markdown with GitHub alerts. Raw HTML shows as literal
 * text, except in a stored document, which the render worker parses and sanitizes by `documentSchema` (`lib/render-worker/document.ts`)
 * and which renders through the same components. Fenced `mermaid` blocks render as diagrams and other fences as code frames named by
 * their language.
 */
export const Markdown = memo(function Markdown(props: MarkdownProps) {
  const className = markdownClass(props.size, props.className);
  return (
    <MarkdownBoundary text={props.text} className={className}>
      {props.document ? <Document {...props} /> : <Parsed {...props} />}
    </MarkdownBoundary>
  );
});

function Parsed(props: MarkdownProps) {
  const components = useMarkdownComponents(props);
  return (
    <div className={markdownClass(props.size, props.className)}>
      <ReactMarkdown remarkPlugins={markdownPlugins} urlTransform={markdownUrlTransform} components={components}>
        {props.text}
      </ReactMarkdown>
    </div>
  );
}

/** A stored document: its loading state while the render worker parses it, the text without formatting when parsing fails or runs out of time. */
function Document(props: MarkdownProps) {
  const outcome = useRenderJob({ kind: 'document', text: props.text });
  const reveal = useReveal(!outcome, props.text, props.loadingShown ? 0 : undefined);
  if (!outcome)
    return (
      <Loading immediate={props.loadingShown} skeleton={<LinesSkeleton lines={14} className={props.className} />}>
        {props.loading ?? 'Loading…'}
      </Loading>
    );
  if (!outcome.result) return <Unformatted text={props.text} className={markdownClass(props.size, props.className)} />;
  return <DocumentTree {...props} className={cn(props.className, reveal)} tree={outcome.result} />;
}

/** A stored document from its parsed tree (`documentTree` in the render worker), through the component map of every Markdown surface. */
export function DocumentTree({ tree, ...props }: MarkdownProps & { tree: Root }) {
  const components = useMarkdownComponents({ ...props, document: true });
  const content = useMemo(
    () =>
      toJsxRuntime(tree, {
        Fragment,
        jsx,
        jsxs,
        components: components as Partial<JsxComponents>,
        ignoreInvalidStyle: true,
        passKeys: true,
        passNode: true,
      }),
    [tree, components],
  );
  // The browser looks for the URL's fragment before the document is parsed, so a heading it names is revealed once rendered.
  useEffect(() => {
    let id: string;
    try {
      id = decodeURIComponent(window.location.hash.slice(1));
    } catch {
      return;
    }
    if (id.startsWith('user-content-')) document.getElementById(id)?.scrollIntoView();
  }, [tree]);
  return <div className={markdownClass(props.size, props.className)}>{content}</div>;
}

function Unformatted({ text, className }: { text: string; className: string }) {
  return (
    <div className={className}>
      <p className="text-sm text-muted-foreground">This text could not be formatted. It is shown as plain text.</p>
      <pre className="font-sans whitespace-pre-wrap">{text}</pre>
    </div>
  );
}

type BoundaryProps = { text: string; className: string; children: ReactNode };
type BoundaryState = { text?: string; failed: boolean };
/**
 * Shows the text without formatting when rendering it fails, so one message or document never takes the page down. Parsing and rendering
 * recurse per nesting level, so Markdown or HTML nested about a thousand levels deep exceeds the call stack. A new text is rendered again.
 */
export class MarkdownBoundary extends Component<BoundaryProps, BoundaryState> {
  state: BoundaryState = { failed: false };
  static getDerivedStateFromProps(props: BoundaryProps, state: BoundaryState): Partial<BoundaryState> | null {
    return props.text === state.text ? null : { text: props.text, failed: false };
  }
  static getDerivedStateFromError(): Partial<BoundaryState> {
    return { failed: true };
  }
  render() {
    return this.state.failed ? <Unformatted text={this.props.text} className={this.props.className} /> : this.props.children;
  }
}
