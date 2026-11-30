import { useEffect, useImperativeHandle, useRef, type Ref } from 'react';
import { defaultKeymap, history, historyKeymap } from '@codemirror/commands';
import { Compartment, EditorSelection, EditorState, Prec, RangeSetBuilder } from '@codemirror/state';
import { Decoration, EditorView, keymap, placeholder, ViewPlugin, type DecorationSet, type ViewUpdate } from '@codemirror/view';
import { cspNonce } from '@/lib/csp';
import { repositoryUnits, unitNames, type UnitName } from './folding';
import { highlights, readQuery } from './syntax';

export type QueryEditorHandle = {
  focus: () => void;
  /** Inserts text at the cursor, separated by a space, and focuses the editor. */
  insert: (text: string) => void;
  /** Replaces the whole text without submitting it, places the cursor at the end and focuses the editor. */
  replace: (text: string) => void;
  /** Replaces `from`–`to` with `text` and places the cursor after it. */
  apply: (from: number, to: number, text: string) => void;
  text: () => string;
};

/** Keys the query menu may take before the editor: it returns whether it handled the key. */
export type MenuKey = 'ArrowDown' | 'ArrowUp' | 'Enter' | 'Tab' | 'Escape' | 'Open';

const mark = (className: string) => Decoration.mark({ class: className });
const marks = {
  field: mark('cq-field'),
  value: mark('cq-value'),
  operator: mark('cq-operator'),
  phrase: mark('cq-string'),
  regex: mark('cq-regex'),
  paren: mark('cq-paren'),
  invalid: mark('cq-invalid'),
};

/** Syntax classes from the query lexer. */
function decorations(state: EditorState): DecorationSet {
  const builder = new RangeSetBuilder<Decoration>();
  for (const span of highlights(readQuery(state.doc.toString()))) builder.add(span.from, span.to, marks[span.style]);
  return builder.finish();
}

const attributes = new Compartment();
const hint = new Compartment();
const names = new Compartment();
const highlighter = ViewPlugin.fromClass(
  class {
    decorations: DecorationSet;
    constructor(view: EditorView) {
      this.decorations = decorations(view.state);
    }
    update(update: ViewUpdate) {
      if (update.docChanged) this.decorations = decorations(update.state);
    }
  },
  { decorations: (plugin) => plugin.decorations },
);

// Newlines typed or pasted become spaces: the query is one line that wraps.
const singleLine = EditorState.transactionFilter.of((transaction) =>
  transaction.newDoc.lines > 1
    ? [
        transaction,
        {
          changes: { from: 0, to: transaction.newDoc.length, insert: transaction.newDoc.toString().replace(/\r?\n/g, ' ') },
          sequential: true,
        },
      ]
    : transaction,
);

const theme = EditorView.theme({
  '&': { flex: '1', minWidth: '0', fontSize: '0.875rem', backgroundColor: 'transparent' },
  // Touch browsers zoom into a focused field whose text is smaller than 16 px.
  '@media (pointer: coarse)': { '&': { fontSize: '1rem' } },
  '&.cm-focused': { outline: 'none' },
  '.cm-scroller': { fontFamily: 'var(--font-mono)', lineHeight: '1.5rem', maxHeight: '7.5rem', overflowY: 'auto', scrollbarWidth: 'thin' },
  '.cm-content': { padding: '0.5rem 0', caretColor: 'var(--primary)' },
  '.cm-line': { padding: '0' },
  '.cm-placeholder': { color: 'var(--muted-foreground)' },
  '.cm-cursor': { borderLeftColor: 'var(--primary)' },
  '&.cm-focused .cm-selectionBackground, .cm-selectionBackground, ::selection': { backgroundColor: 'var(--primary-container) !important' },
  '.cq-field': { color: 'var(--syntax-keyword)' },
  '.cq-value': { color: 'var(--foreground)' },
  '.cq-operator': { color: 'var(--syntax-function)', fontWeight: '600' },
  '.cq-string': { color: 'var(--syntax-string)' },
  '.cq-regex': { color: 'var(--syntax-constant)' },
  '.cq-paren': { color: 'var(--muted-foreground)' },
  '.cq-invalid': { textDecoration: 'underline wavy var(--danger)', textUnderlineOffset: '4px', textDecorationSkipInk: 'none' },
  // A shortened repository filter: one unit on the muted surface, 2 px inside the line so wrapped lines keep their height.
  '.cq-unit': {
    display: 'inline-flex',
    alignItems: 'center',
    gap: '0.25rem',
    height: '1.25rem',
    padding: '0 0.25rem',
    margin: '0 0.0625rem',
    borderRadius: '0.25rem',
    border: '1px solid var(--border)',
    backgroundColor: 'var(--muted)',
    verticalAlign: 'middle',
    cursor: 'text',
  },
  '.cq-unit-selected': { backgroundColor: 'var(--primary-container)', borderColor: 'var(--primary)' },
  '.cq-unit-icon': { width: '0.875rem', height: '0.875rem', flexShrink: '0', color: 'var(--foreground)' },
  '.cq-unit-name': { color: 'var(--foreground)' },
});

/**
 * The search query input: one line that wraps to at most five, Enter submits, Shift+Enter
 * asks Corfedo with the text, and exact repository filters are shortened. The query menu takes the arrow keys, Tab, Enter on an
 * option the user moved to, and Esc through `onMenuKey`. `value` is the submitted query; it replaces the text only when it
 * changes, so a draft survives other URL changes.
 */
export function QueryEditor({
  ref,
  value,
  describedBy,
  placeholderText,
  unitName,
  menuId,
  activeOption,
  onSubmit,
  onAsk,
  onChange,
  onMenuKey,
  onBlur,
}: {
  ref?: Ref<QueryEditorHandle>;
  value: string;
  describedBy?: string;
  placeholderText: string;
  unitName: UnitName;
  /** The query menu's listbox while it is open, and its option the user moved to. */
  menuId?: string;
  activeOption?: string;
  onSubmit: (text: string) => void;
  onAsk: (text: string) => void;
  /** The text or the cursor changed; `typed` is set when the user changed the text. */
  onChange: (text: string, cursor: number, typed: boolean) => void;
  onMenuKey: (key: MenuKey) => boolean;
  onBlur: () => void;
}) {
  const host = useRef<HTMLDivElement>(null);
  const view = useRef<EditorView>(null);
  const latest = useRef({ onSubmit, onAsk, onChange, onMenuKey, onBlur });
  latest.current = { onSubmit, onAsk, onChange, onMenuKey, onBlur };

  useEffect(() => {
    const submit = (editor: EditorView) => {
      latest.current.onSubmit(editor.state.doc.toString());
      return true;
    };
    const menu = (key: MenuKey) => () => latest.current.onMenuKey(key);
    const editor = new EditorView({
      parent: host.current!,
      state: EditorState.create({
        doc: value,
        selection: EditorSelection.cursor(value.length),
        extensions: [
          EditorView.cspNonce.of(cspNonce),
          attributes.of([]),
          names.of(unitNames.of(unitName)),
          highlighter,
          singleLine,
          history(),
          repositoryUnits,
          Prec.highest(
            keymap.of([
              // Enter takes an option the user moved to; otherwise it submits, so prose that starts a field name still submits.
              { key: 'Enter', run: (editor) => latest.current.onMenuKey('Enter') || submit(editor) },
              // Tab accepts the highlighted completion or the first; without completions it moves focus as usual.
              { key: 'Tab', run: menu('Tab') },
              { key: 'ArrowDown', run: menu('ArrowDown') },
              { key: 'ArrowUp', run: menu('ArrowUp') },
              { key: 'Escape', run: menu('Escape') },
              { key: 'Ctrl-Space', run: menu('Open') },
              // Empty text asks nothing.
              {
                key: 'Shift-Enter',
                run: (editor) => {
                  const text = editor.state.doc.toString().trim();
                  if (text) latest.current.onAsk(text);
                  return true;
                },
              },
            ]),
          ),
          keymap.of([...defaultKeymap, ...historyKeymap]),
          hint.of(placeholder(placeholderText)),
          EditorView.lineWrapping,
          theme,
          EditorView.updateListener.of((update) => {
            if (update.docChanged || update.selectionSet)
              latest.current.onChange(
                update.state.doc.toString(),
                update.state.selection.main.head,
                update.transactions.some(
                  (transaction) =>
                    transaction.isUserEvent('input') ||
                    transaction.isUserEvent('delete') ||
                    transaction.isUserEvent('undo') ||
                    transaction.isUserEvent('redo'),
                ),
              );
            if (update.focusChanged && !update.view.hasFocus) latest.current.onBlur();
          }),
          EditorView.contentAttributes.of({
            'aria-label': 'Search query',
            spellcheck: 'false',
            autocapitalize: 'off',
            autocorrect: 'off',
            translate: 'no',
            'data-query-editor': '',
          }),
        ],
      }),
    });
    view.current = editor;
    return () => {
      editor.destroy();
      view.current = null;
    };
    // The editor is created once; later props reach it through effects and `latest`.
  }, []);

  useEffect(() => {
    const editor = view.current;
    if (!editor || editor.state.doc.toString() === value) return;
    editor.dispatch({ changes: { from: 0, to: editor.state.doc.length, insert: value }, selection: EditorSelection.cursor(value.length) });
  }, [value]);
  useEffect(() => {
    // The editor is a combobox while the query menu is open.
    const menu: Record<string, string> = menuId
      ? {
          role: 'combobox',
          'aria-expanded': 'true',
          'aria-controls': menuId,
          'aria-autocomplete': 'list',
          ...(activeOption ? { 'aria-activedescendant': activeOption } : {}),
        }
      : {};
    view.current?.dispatch({
      effects: attributes.reconfigure(
        EditorView.contentAttributes.of({ ...(describedBy ? { 'aria-describedby': describedBy } : {}), ...menu }),
      ),
    });
  }, [describedBy, menuId, activeOption]);
  useEffect(() => {
    view.current?.dispatch({ effects: names.reconfigure(unitNames.of(unitName)) });
  }, [unitName]);
  // The placeholder names the searchable repositories, which load after the editor.
  useEffect(() => {
    view.current?.dispatch({ effects: hint.reconfigure(placeholder(placeholderText)) });
  }, [placeholderText]);

  useImperativeHandle(
    ref,
    () => ({
      focus: () => view.current?.focus(),
      text: () => view.current?.state.doc.toString() ?? '',
      insert: (text) => {
        const editor = view.current;
        if (!editor) return;
        // Focus comes first: a change made while a button still has the focus would report the editor's blur with it and close the query menu.
        editor.focus();
        const { from, to } = editor.state.selection.main;
        const before = editor.state.sliceDoc(Math.max(0, from - 1), from);
        const insert = (before && !/\s/.test(before) ? ' ' : '') + text;
        editor.dispatch({
          changes: { from, to, insert },
          selection: EditorSelection.cursor(from + insert.length),
          scrollIntoView: true,
          userEvent: 'input',
        });
      },
      replace: (text) => {
        const editor = view.current;
        if (!editor) return;
        editor.dispatch({
          changes: { from: 0, to: editor.state.doc.length, insert: text },
          selection: EditorSelection.cursor(text.length),
          scrollIntoView: true,
        });
        editor.focus();
      },
      apply: (from, to, text) => {
        const editor = view.current;
        if (!editor) return;
        editor.dispatch({
          changes: { from, to, insert: text },
          selection: EditorSelection.cursor(from + text.length),
          scrollIntoView: true,
          userEvent: 'input.complete',
        });
        editor.focus();
      },
    }),
    [],
  );

  return <div ref={host} className="flex min-w-0 flex-1" />;
}
