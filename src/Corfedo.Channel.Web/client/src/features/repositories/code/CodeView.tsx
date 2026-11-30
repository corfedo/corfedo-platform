import { useEffect, useImperativeHandle, useRef, type Ref } from 'react';
import { EditorState, RangeSetBuilder, StateEffect, StateField, type Range, type Text } from '@codemirror/state';
import {
  Decoration,
  EditorView,
  GutterMarker,
  ViewPlugin,
  WidgetType,
  gutterLineClass,
  keymap,
  lineNumbers,
  type DecorationSet,
  type ViewUpdate,
} from '@codemirror/view';
import { closeSearchPanel, openSearchPanel, search, searchKeymap, searchPanelOpen } from '@codemirror/search';
import { cspNonce } from '@/lib/csp';
import { tokenizeFile } from '@/lib/render-worker/client';
import { hasGrammar } from '@/lib/syntax/languages';
import { FileTokens } from '@/lib/syntax/roleTokens';
import { syntaxMarks } from './syntaxMarks';
import { layeredLines, type LineRange } from './url';

export type CodeViewHandle = { toggleSearch: () => void; openSearch: () => void };
/** An identifier the user asked about, with the viewport rectangle of its first character for anchoring a popover. */
export type Identifier = { name: string; rect: { left: number; top: number; bottom: number } };

/** Lines longer than this show their first part with an expand control; offsets and search still cover the whole line. */
const longLine = 5_000;

type Layers = { evidence?: LineRange; definition?: LineRange };
const setLayers = StateEffect.define<Layers>();
const layers = StateField.define<Layers>({
  create: () => ({}),
  update: (value, transaction) => transaction.effects.reduce((current, effect) => (effect.is(setLayers) ? effect.value : current), value),
});

// Evidence and definition line backgrounds; evidence wins where both apply.
const evidenceLine = Decoration.line({ class: 'cb-evidence' }),
  definitionLine = Decoration.line({ class: 'cb-definition' });
const lineBackgrounds = StateField.define<DecorationSet>({
  create: () => Decoration.none,
  update(value, transaction) {
    if (!transaction.effects.some((effect) => effect.is(setLayers))) return value;
    const { doc } = transaction.state;
    const builder = new RangeSetBuilder<Decoration>();
    for (const { line, evidence } of layeredLines(transaction.state.field(layers), doc.lines))
      builder.add(doc.line(line).from, doc.line(line).from, evidence ? evidenceLine : definitionLine);
    return builder.finish();
  },
  provide: (field) => EditorView.decorations.from(field),
});

// Gutter cues for both layers: the definition band and the evidence bar can show together.
const gutterMarker = (className: string) =>
  new (class extends GutterMarker {
    elementClass = className;
  })();
const gutterMarkers = {
  evidence: gutterMarker('cb-evidence'),
  definition: gutterMarker('cb-definition'),
  both: gutterMarker('cb-evidence cb-definition'),
};
const gutterBands = gutterLineClass.compute([layers], (state) => {
  const builder = new RangeSetBuilder<GutterMarker>();
  for (const { line, evidence, definition } of layeredLines(state.field(layers), state.doc.lines))
    builder.add(
      state.doc.line(line).from,
      state.doc.line(line).from,
      evidence && definition ? gutterMarkers.both : evidence ? gutterMarkers.evidence : gutterMarkers.definition,
    );
  return builder.finish();
});

/* The lines outside an excerpt are hidden; the document stays the whole file, so line numbers, layers and tokens need no offset. */
const setExcerpt = StateEffect.define<LineRange | undefined>();
const excerptDecorations = (doc: Text, excerpt: LineRange | undefined) => {
  if (!excerpt) return Decoration.none;
  const hidden: Range<Decoration>[] = [];
  const first = Math.min(Math.max(1, excerpt.start), doc.lines),
    last = Math.min(Math.max(first, excerpt.end), doc.lines);
  if (first > 1) hidden.push(Decoration.replace({ block: true }).range(0, doc.line(first - 1).to));
  if (last < doc.lines) hidden.push(Decoration.replace({ block: true }).range(doc.line(last + 1).from, doc.length));
  return Decoration.set(hidden);
};
const excerpt = StateField.define<DecorationSet>({
  create: () => Decoration.none,
  update: (value, transaction) =>
    transaction.effects.reduce(
      (current, effect) => (effect.is(setExcerpt) ? excerptDecorations(transaction.state.doc, effect.value) : current),
      value,
    ),
  provide: (field) => EditorView.decorations.from(field),
});

/* The match layer: UTF-16 ranges over the document. */
const matchMark = Decoration.mark({ class: 'cb-match' });
const setMatches = StateEffect.define<readonly [number, number][]>();
const matches = StateField.define<DecorationSet>({
  create: () => Decoration.none,
  update: (value, transaction) =>
    transaction.effects.reduce(
      (current, effect) =>
        !effect.is(setMatches)
          ? current
          : Decoration.set(
              effect.value
                .map(([from, to]) => [Math.min(from, transaction.state.doc.length), Math.min(to, transaction.state.doc.length)])
                .filter(([from, to]) => to > from)
                .map(([from, to]) => matchMark.range(from, to)),
              true,
            ),
      value,
    ),
  provide: (field) => EditorView.decorations.from(field),
});

/* Each visible line carries its number in `data-line`, so a text selection maps to a line range (SelectionContextAction). */
const lineNumberAttributes = (view: EditorView) => {
  const { doc } = view.state;
  const builder = new RangeSetBuilder<Decoration>();
  let next = 1;
  for (const { from, to } of view.visibleRanges) {
    const last = doc.lineAt(to).number;
    for (let number = Math.max(next, doc.lineAt(from).number); number <= last; number++)
      builder.add(doc.line(number).from, doc.line(number).from, Decoration.line({ attributes: { 'data-line': `${number}` } }));
    next = last + 1;
  }
  return builder.finish();
};
const lineNumberData = ViewPlugin.fromClass(
  class {
    decorations: DecorationSet;
    constructor(view: EditorView) {
      this.decorations = lineNumberAttributes(view);
    }
    update(update: ViewUpdate) {
      if (update.viewportChanged || update.docChanged) this.decorations = lineNumberAttributes(update.view);
    }
  },
  { decorations: (plugin) => plugin.decorations },
);

const tokensChanged = StateEffect.define<null>();
/** Syntax colors of the visible lines from the file's role tokens. */
const syntaxColors = (tokens: FileTokens) =>
  ViewPlugin.fromClass(
    class {
      decorations: DecorationSet;
      constructor(view: EditorView) {
        this.decorations = syntaxMarks(view.state.doc, view.visibleRanges, tokens);
      }
      update(update: ViewUpdate) {
        if (
          update.viewportChanged ||
          update.transactions.some((transaction) => transaction.effects.some((effect) => effect.is(tokensChanged)))
        )
          this.decorations = syntaxMarks(update.state.doc, update.view.visibleRanges, tokens);
      }
    },
    { decorations: (plugin) => plugin.decorations },
  );

const expandLine = StateEffect.define<number>();
const expandedLines = StateField.define<ReadonlySet<number>>({
  create: () => new Set(),
  update: (value, transaction) =>
    transaction.effects.reduce((current, effect) => (effect.is(expandLine) ? new Set([...current, effect.value]) : current), value),
});
class MoreWidget extends WidgetType {
  constructor(
    readonly line: number,
    readonly hidden: number,
  ) {
    super();
  }
  eq(other: MoreWidget) {
    return other.line === this.line && other.hidden === this.hidden;
  }
  toDOM(view: EditorView) {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'cb-more';
    button.textContent = `Show ${this.hidden.toLocaleString('en-US')} more characters`;
    button.onclick = () => view.dispatch({ effects: expandLine.of(this.line) });
    return button;
  }
  ignoreEvent() {
    return false;
  }
}
/** Lines above the long-line limit end in an expand control until expanded. */
function longLineDecorations(state: EditorState) {
  const builder = new RangeSetBuilder<Decoration>();
  const expanded = state.field(expandedLines);
  for (let number = 1; number <= state.doc.lines; number++) {
    const line = state.doc.line(number);
    if (line.length > longLine && !expanded.has(number))
      builder.add(line.from + longLine, line.to, Decoration.replace({ widget: new MoreWidget(number, line.length - longLine) }));
  }
  return builder.finish();
}
const longLines = StateField.define<DecorationSet>({
  create: longLineDecorations,
  update: (value, transaction) =>
    transaction.effects.some((effect) => effect.is(expandLine)) ? longLineDecorations(transaction.state) : value,
  provide: (field) => EditorView.decorations.from(field),
});

const theme = EditorView.theme({
  // The editor is as tall as the file and the page scrolls it; long lines scroll sideways inside the editor.
  '&': { backgroundColor: 'var(--card)', color: 'var(--syntax-text)' },
  '&.cm-focused': { outline: 'none' },
  '.cm-scroller': {
    overflowX: 'auto',
    overflowY: 'visible',
    fontFamily: 'var(--font-mono)',
    fontSize: '0.8125rem',
    lineHeight: '1.25rem',
    fontVariantLigatures: 'none',
    scrollbarWidth: 'thin',
  },
  '.cm-content': { padding: '0.5rem 0', caretColor: 'var(--foreground)' },
  '.cm-line': { padding: '0 1rem 0 0.75rem' },
  '.cm-gutters': { backgroundColor: 'var(--card)', color: 'var(--muted-foreground)', border: 'none' },
  '.cm-lineNumbers .cm-gutterElement': {
    padding: '0 0.75rem 0 1rem',
    minWidth: '3.5rem',
    cursor: 'pointer',
    fontVariantNumeric: 'tabular-nums',
    userSelect: 'none',
  },
  '.cm-lineNumbers .cm-gutterElement:hover': { color: 'var(--foreground)' },
  '.cb-more': {
    marginLeft: '0.5rem',
    padding: '0 0.375rem',
    borderRadius: '0.25rem',
    border: '1px solid var(--border)',
    background: 'var(--muted)',
    color: 'var(--foreground)',
    fontFamily: 'var(--font-sans)',
    fontSize: '0.75rem',
    lineHeight: '1rem',
    cursor: 'pointer',
  },
  '.cm-panels': { backgroundColor: 'var(--muted)', color: 'var(--foreground)' },
  '.cm-panels.cm-panels-top': { top: '2.5rem', borderBottom: '1px solid var(--border)' },
  '.cm-panel.cm-search': {
    padding: '0.375rem 2.25rem 0.375rem 0.5rem',
    fontFamily: 'var(--font-sans)',
    fontSize: '0.8125rem',
    display: 'flex',
    flexWrap: 'wrap',
    alignItems: 'center',
    gap: '0.25rem 0.5rem',
  },
  '.cm-panel.cm-search br': { display: 'none' },
  '.cm-panel.cm-search label': {
    display: 'inline-flex',
    alignItems: 'center',
    gap: '0.25rem',
    fontSize: '0.75rem',
    color: 'var(--muted-foreground)',
  },
  '.cm-panel.cm-search [name=replace], .cm-panel.cm-search [name=replace] ~ button': { display: 'none' },
  '.cm-textfield': {
    height: '1.75rem',
    margin: '0',
    padding: '0 0.5rem',
    borderRadius: '0.5rem',
    border: '1px solid var(--input)',
    background: 'var(--card)',
    color: 'var(--foreground)',
    fontFamily: 'var(--font-mono)',
    fontSize: '0.8125rem',
  },
  '.cm-button': {
    height: '1.75rem',
    margin: '0',
    padding: '0 0.625rem',
    borderRadius: '0.5rem',
    border: '1px solid var(--border)',
    backgroundImage: 'none',
    background: 'var(--card)',
    color: 'var(--foreground)',
    fontSize: '0.75rem',
    textTransform: 'none',
  },
  '.cm-button:hover': { background: 'var(--accent)' },
  '.cm-panel.cm-search [name=close]': {
    top: '0.375rem',
    right: '0.5rem',
    width: '1.75rem',
    height: '1.75rem',
    borderRadius: '0.5rem',
    fontSize: '1rem',
    color: 'var(--muted-foreground)',
  },
});

const identifierAt = (view: EditorView, position: number): Identifier | undefined => {
  const word = view.state.wordAt(position);
  const rect = word && view.coordsAtPos(word.from);
  return word && rect ? { name: view.state.sliceDoc(word.from, word.to), rect } : undefined;
};

/**
 * A read-only file in CodeMirror: real line numbers, syntax colors from Shiki tokens computed in a worker, the evidence and
 * definition layers, and the match layer on `matches` (UTF-16 ranges over `text`). `excerpt` shows only those lines. With `handle`,
 * search in file is CodeMirror search, whose matches carry the match layer, and `onSearchPanel` follows whether its bar is open.
 * Clicking a line number selects it and Shift-click extends (`onLines`); Ctrl/⌘-click or F12 on an identifier asks for its
 * definition (`onDefinition`), Shift+F12 for its usages (`onUsages`). `reveal` scrolls a line into view whenever its key changes.
 */
export function CodeView({
  text,
  language,
  evidence,
  definition,
  excerpt: shown,
  matches: matched,
  reveal,
  onLines,
  onDefinition,
  onUsages,
  onSearchPanel,
  handle,
  label,
}: {
  text: string;
  language?: string;
  evidence?: LineRange;
  definition?: LineRange;
  excerpt?: LineRange;
  matches?: readonly [number, number][];
  reveal?: { line: number; key: string };
  onLines?: (line: number, extend: boolean) => void;
  onDefinition?: (identifier: Identifier) => void;
  onUsages?: (name: string) => void;
  onSearchPanel?: (open: boolean) => void;
  handle?: Ref<CodeViewHandle>;
  label: string;
}) {
  const parent = useRef<HTMLDivElement>(null);
  const view = useRef<EditorView | null>(null);
  const callbacks = useRef({ onLines, onDefinition, onUsages, onSearchPanel });
  callbacks.current = { onLines, onDefinition, onUsages, onSearchPanel };

  const searchable = !!handle;
  useImperativeHandle(
    handle,
    () => ({
      toggleSearch: () => {
        const editor = view.current;
        if (editor) (searchPanelOpen(editor.state) ? closeSearchPanel : openSearchPanel)(editor);
      },
      // Opening an open bar focuses and selects its field.
      openSearch: () => {
        if (view.current) openSearchPanel(view.current);
      },
    }),
    [],
  );

  useEffect(() => {
    const tokens = new FileTokens();
    const editor = new EditorView({
      parent: parent.current!,
      state: EditorState.create({
        doc: text,
        extensions: [
          EditorView.cspNonce.of(cspNonce),
          EditorState.readOnly.of(true),
          EditorState.lineSeparator.of('\n'),
          theme,
          EditorView.contentAttributes.of({ 'aria-label': label, 'aria-readonly': 'true' }),
          lineNumbers({
            domEventHandlers: {
              mousedown: (editor, block, event) => {
                if ((event as MouseEvent).button !== 0 || !callbacks.current.onLines) return false;
                callbacks.current.onLines(editor.state.doc.lineAt(block.from).number, (event as MouseEvent).shiftKey);
                return true;
              },
            },
          }),
          layers,
          lineBackgrounds,
          gutterBands,
          expandedLines,
          longLines,
          excerpt,
          matches,
          lineNumberData,
          syntaxColors(tokens),
          searchable ? search({ top: true }) : [],
          keymap.of([
            {
              key: 'F12',
              run: (editor) => {
                const identifier = callbacks.current.onDefinition && identifierAt(editor, editor.state.selection.main.head);
                if (identifier) callbacks.current.onDefinition!(identifier);
                return !!identifier;
              },
            },
            {
              key: 'Shift-F12',
              run: (editor) => {
                const identifier = callbacks.current.onUsages && identifierAt(editor, editor.state.selection.main.head);
                if (identifier) callbacks.current.onUsages!(identifier.name);
                return !!identifier;
              },
            },
            ...(searchable ? searchKeymap : []),
          ]),
          EditorView.updateListener.of((update) => {
            const open = searchPanelOpen(update.state);
            if (open !== searchPanelOpen(update.startState)) callbacks.current.onSearchPanel?.(open);
          }),
          EditorView.domEventHandlers({
            mousedown: (event, editor) => {
              if (event.button !== 0 || !(event.metaKey || event.ctrlKey) || !callbacks.current.onDefinition) return false;
              const position = editor.posAtCoords({ x: event.clientX, y: event.clientY });
              const identifier = position == null ? undefined : identifierAt(editor, position);
              if (!identifier) return false;
              event.preventDefault();
              callbacks.current.onDefinition(identifier);
              return true;
            },
          }),
        ],
      }),
    });
    view.current = editor;
    callbacks.current.onSearchPanel?.(false);
    const stop =
      language && hasGrammar(language)
        ? tokenizeFile(text, language, tokens, () => editor.dispatch({ effects: tokensChanged.of(null) }))
        : undefined;
    return () => {
      stop?.();
      editor.destroy();
      view.current = null;
    };
  }, [text, language, label, searchable]);

  useEffect(() => {
    view.current?.dispatch({ effects: setLayers.of({ evidence, definition }) });
  }, [text, evidence?.start, evidence?.end, definition?.start, definition?.end]);

  useEffect(() => {
    view.current?.dispatch({ effects: setExcerpt.of(shown) });
  }, [text, shown?.start, shown?.end]);

  useEffect(() => {
    view.current?.dispatch({ effects: setMatches.of(matched ?? []) });
  }, [text, matched]);

  useEffect(() => {
    const editor = view.current;
    if (!editor || !reveal) return;
    const line = editor.state.doc.line(Math.min(Math.max(1, reveal.line), editor.state.doc.lines));
    editor.dispatch({ effects: EditorView.scrollIntoView(line.from, { y: 'center' }) });
  }, [text, reveal?.key]);

  return <div ref={parent} className="code-view" />;
}
