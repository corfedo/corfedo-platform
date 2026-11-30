import { expect, it } from 'vitest';
import { chooseOne, select, type Choice } from './selectionState';

const choice = (id: string): Choice => ({ id, name: `Entry ${id}` });

it('clears the single choice when the chosen row is chosen again', () => {
  expect(chooseOne(undefined, choice('a'))).toEqual(choice('a'));
  expect(chooseOne(choice('a'), choice('b'))).toEqual(choice('b'));
  expect(chooseOne(choice('a'), choice('a'))).toBeUndefined();
});

it('toggles entries in the order they were chosen', () => {
  let selection = select([], { type: 'toggle', choice: choice('a') });
  selection = select(selection, { type: 'toggle', choice: choice('b') });
  expect(selection.map((entry) => entry.id)).toEqual(['a', 'b']);
  expect(select(selection, { type: 'toggle', choice: choice('a') }).map((entry) => entry.id)).toEqual(['b']);
});

it('removes one entry or clears all', () => {
  const selection = [choice('a'), choice('b'), choice('c')];
  expect(select(selection, { type: 'remove', id: 'b' }).map((entry) => entry.id)).toEqual(['a', 'c']);
  expect(select(selection, { type: 'remove', id: 'x' })).toEqual(selection);
  expect(select(selection, { type: 'clear' })).toEqual([]);
});

it('never grows past the limit but still removes at the limit', () => {
  const full = [choice('a'), choice('b')];
  expect(select(full, { type: 'toggle', choice: choice('c') }, 2)).toBe(full);
  expect(select(full, { type: 'toggle', choice: choice('a') }, 2).map((entry) => entry.id)).toEqual(['b']);
});
