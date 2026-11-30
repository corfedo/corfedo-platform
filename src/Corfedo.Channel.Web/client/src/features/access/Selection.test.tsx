import { expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { MultiSelect, type Choice, type ChoiceSource } from './Selection';

const source: ChoiceSource = {
  key: ['test'],
  placeholder: 'Search repositories',
  empty: () => 'No repository matches.',
  load: async () => ({ choices: [] }),
};
const choice = (id: string): Choice => ({ id, name: `Entry ${id}` });

it('shows the chosen entries and a collapsed Add button until the search is opened', () => {
  const html = renderToStaticMarkup(
    <MultiSelect label="Repositories" source={source} value={[choice('a'), choice('b')]} onChange={() => {}} />,
  );
  const add = html.match(/<button[^>]*>(?:<svg.*?<\/svg>)?Add repositories<\/button>/)?.[0];
  expect(add).toContain('aria-expanded="false"');
  const panel = add?.match(/aria-controls="([^"]+)"/)?.[1];
  expect(panel).toBeTruthy();
  expect(html).not.toContain(`id="${panel}"`);
  expect(html).not.toContain('role="listbox"');
  expect(html).not.toContain('Done');
  expect([...html.matchAll(/aria-label="Remove ([^"]+)"/g)].map((match) => match[1])).toEqual(['Entry a', 'Entry b']);
  expect(html).toContain('Clear all');
});
