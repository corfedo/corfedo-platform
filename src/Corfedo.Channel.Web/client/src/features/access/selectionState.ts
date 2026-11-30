import type { BrowserDirectoryKind } from '../../api/generated';

/**
 * One entry of a selection list: a member, group or repository, with a second line such as an email or forge host. `groups` are the
 * IDs of a member's groups, where the source knows them.
 */
export type Choice = { id: string; name: string; detail?: string; kind?: BrowserDirectoryKind; groups?: string[] };

/**
 * Why a row already holds what the change grants ("Already a member", "Has Reader"). A `disabled` mark cannot be chosen; an
 * enabled one stays selectable and says what choosing it changes.
 */
export type Mark = { label: string; disabled: boolean };

/** The most entries one change accepts. */
export const selectionLimit = 100;

/** The single-choice list's next value: choosing the chosen row again clears it. */
export const chooseOne = (current: Choice | undefined, choice: Choice) => (current?.id === choice.id ? undefined : choice);

export type SelectionAction = { type: 'toggle'; choice: Choice } | { type: 'remove'; id: string } | { type: 'clear' };

/**
 * The multiple-choice list's next selection, in the order entries were chosen. It is kept across searches and pages, and
 * never grows past `limit`: choosing at the limit changes nothing.
 */
export function select(selection: Choice[], action: SelectionAction, limit = selectionLimit): Choice[] {
  switch (action.type) {
    case 'toggle':
      if (selection.some((entry) => entry.id === action.choice.id)) return selection.filter((entry) => entry.id !== action.choice.id);
      return selection.length >= limit ? selection : [...selection, action.choice];
    case 'remove':
      return selection.filter((entry) => entry.id !== action.id);
    case 'clear':
      return [];
  }
}
