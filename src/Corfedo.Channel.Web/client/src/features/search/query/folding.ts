import {
  EditorSelection,
  Facet,
  Prec,
  RangeSetBuilder,
  StateEffect,
  StateField,
  type EditorState,
  type Extension,
  type StateCommand,
} from '@codemirror/state';
import { Decoration, EditorView, keymap, WidgetType, type DecorationSet } from '@codemirror/view';
import { marks } from '@/components/corfedo/brand/marks';
import { providerMark } from '../../repositories/model';
import { exactRepositories } from './edit';
import { readQuery } from './syntax';

/*
 * Shortened repository filters: a `repo:` or `-repo:` term whose whole value is
 * one exact repository selector is drawn as one unit with the forge icon, the field and the short name. The text is unchanged:
 * copy, history and the URL carry it whole. Clicking a unit, or moving into it with the arrow keys, expands it to its text; the
 * first Backspace at its end selects it and the second removes it.
 */

export type FoldableUnit = { from: number; to: number; negated: boolean; repository: string; text: string };
/** How a unit names its repository: the short name and the forge provider, when known. */
export type UnitName = (canonical: string) => { label: string; provider?: string };

export const unitNames = Facet.define<UnitName, UnitName>({ combine: (values) => values.at(-1) ?? ((name) => ({ label: name })) });

/** The exact single-repository `repo:` and `-repo:` terms of the text. */
export function foldableUnits(text: string): FoldableUnit[] {
  return readQuery(text).flatMap((token) => {
    if (token.kind !== 'filter' || token.unterminated || token.filter!.name !== 'repo' || !token.text) return [];
    const names = exactRepositories(token.text);
    return names?.length === 1
      ? [{ from: token.from, to: token.to, negated: token.negated, repository: names[0], text: text.slice(token.from, token.to) }]
      : [];
  });
}

const expand = StateEffect.define<number>();
/** The start positions of the units the user expanded; a unit folds again once the cursor leaves it. */
const expanded = StateField.define<ReadonlySet<number>>({
  create: () => new Set(),
  update(value, transaction) {
    let next = value;
    if (transaction.docChanged) next = new Set([...next].map((position) => transaction.changes.mapPos(position)));
    for (const effect of transaction.effects) if (effect.is(expand)) next = new Set([...next, effect.value]);
    if (next.size === 0) return next;
    const head = transaction.state.selection.main.head;
    const units = foldableUnits(transaction.state.doc.toString());
    return new Set([...next].filter((position) => units.some((unit) => unit.from === position && head >= unit.from && head <= unit.to)));
  },
});

/** The units drawn shortened: every foldable unit the user has not expanded. */
export const foldedUnits = (state: EditorState) => {
  const open = state.field(expanded);
  return foldableUnits(state.doc.toString()).filter((unit) => !open.has(unit.from));
};

class UnitWidget extends WidgetType {
  constructor(
    readonly unit: FoldableUnit,
    readonly label: string,
    readonly provider: string | undefined,
    readonly selected: boolean,
  ) {
    super();
  }
  eq(other: UnitWidget) {
    return (
      other.unit.text === this.unit.text &&
      other.label === this.label &&
      other.provider === this.provider &&
      other.selected === this.selected
    );
  }
  toDOM(view: EditorView) {
    const element = document.createElement('span');
    element.className = `cq-unit${this.selected ? ' cq-unit-selected' : ''}`;
    element.setAttribute('role', 'button');
    element.setAttribute('aria-label', this.unit.text);
    element.title = this.unit.text;
    element.append(icon(this.provider));
    const field = document.createElement('span');
    field.className = 'cq-field';
    field.textContent = this.unit.negated ? '-repo:' : 'repo:';
    const value = document.createElement('span');
    value.className = 'cq-unit-name';
    value.textContent = this.label;
    element.append(field, value);
    element.addEventListener('mousedown', (event) => {
      event.preventDefault();
      const from = view.posAtDOM(element);
      const unit = foldableUnits(view.state.doc.toString()).find((item) => item.from === from);
      if (!unit) return;
      view.dispatch({ effects: expand.of(unit.from), selection: EditorSelection.cursor(unit.to) });
      view.focus();
    });
    return element;
  }
  ignoreEvent() {
    return true;
  }
}

const svg = 'http://www.w3.org/2000/svg';
/** The forge logo, or the generic repository mark, as DOM for the widget. */
function icon(provider?: string) {
  const mark = provider ? providerMark(provider) : undefined;
  const element = document.createElementNS(svg, 'svg');
  element.setAttribute('aria-hidden', 'true');
  element.setAttribute('class', 'cq-unit-icon');
  if (mark) {
    const { viewBox, path, ...shape } = marks[mark];
    element.setAttribute('viewBox', viewBox);
    element.setAttribute('fill', 'currentColor');
    const shapePath = document.createElementNS(svg, 'path');
    shapePath.setAttribute('d', path);
    if ('fillRule' in shape && shape.fillRule) {
      shapePath.setAttribute('fill-rule', shape.fillRule);
      shapePath.setAttribute('clip-rule', shape.fillRule);
    }
    element.append(shapePath);
  } else {
    // Lucide's git-branch, as the repository pages draw providers without a logo.
    element.setAttribute('viewBox', '0 0 24 24');
    element.setAttribute('fill', 'none');
    element.setAttribute('stroke', 'currentColor');
    element.setAttribute('stroke-width', '2');
    for (const d of ['M6 3v12', 'M18 9a3 3 0 1 0 0-6 3 3 0 0 0 0 6z', 'M6 21a3 3 0 1 0 0-6 3 3 0 0 0 0 6z', 'M15 6a9 9 0 0 0-9 9']) {
      const shapePath = document.createElementNS(svg, 'path');
      shapePath.setAttribute('d', d);
      element.append(shapePath);
    }
  }
  return element;
}

const decorations = StateField.define<DecorationSet>({
  create: (state) => build(state),
  update: (value, transaction) =>
    transaction.docChanged ||
    transaction.selection ||
    transaction.effects.length ||
    transaction.startState.facet(unitNames) !== transaction.state.facet(unitNames)
      ? build(transaction.state)
      : value,
  provide: (field) => EditorView.decorations.from(field),
});

function build(state: EditorState) {
  const builder = new RangeSetBuilder<Decoration>();
  const name = state.facet(unitNames);
  const selection = state.selection.main;
  for (const unit of foldedUnits(state)) {
    const { label, provider } = name(unit.repository);
    const selected = !selection.empty && selection.from <= unit.from && selection.to >= unit.to;
    builder.add(unit.from, unit.to, Decoration.replace({ widget: new UnitWidget(unit, label, provider, selected) }));
  }
  return builder.finish();
}

/** The folded unit that ends, or starts, at the cursor. */
const unitAt = (state: EditorState, side: 'end' | 'start') => {
  const head = state.selection.main;
  if (!head.empty) return undefined;
  return foldedUnits(state).find((unit) => (side === 'end' ? unit.to === head.head : unit.from === head.head));
};

/** ← at the end of a unit expands it and moves into it. */
export const expandUnitBefore: StateCommand = ({ state, dispatch }) => {
  const unit = unitAt(state, 'end');
  if (!unit) return false;
  dispatch(state.update({ effects: expand.of(unit.from), selection: EditorSelection.cursor(unit.to - 1), scrollIntoView: true }));
  return true;
};
/** → at the start of a unit expands it and moves into it. */
export const expandUnitAfter: StateCommand = ({ state, dispatch }) => {
  const unit = unitAt(state, 'start');
  if (!unit) return false;
  dispatch(state.update({ effects: expand.of(unit.from), selection: EditorSelection.cursor(unit.from + 1), scrollIntoView: true }));
  return true;
};
/** The first Backspace at the end of a unit selects it; the second deletes the selection as usual, and Undo restores it. */
export const selectUnitBefore: StateCommand = ({ state, dispatch }) => {
  const unit = unitAt(state, 'end');
  if (!unit) return false;
  dispatch(state.update({ selection: EditorSelection.range(unit.from, unit.to) }));
  return true;
};

const keys = Prec.high(
  keymap.of([
    { key: 'ArrowLeft', run: expandUnitBefore },
    { key: 'ArrowRight', run: expandUnitAfter },
    { key: 'Backspace', run: selectUnitBefore },
  ]),
);

/** Shortened repository filters; `unitNames` supplies the names and forges shown. */
export const repositoryUnits: Extension = [
  expanded,
  decorations,
  keys,
  EditorView.atomicRanges.of((view) => view.state.field(decorations)),
];
