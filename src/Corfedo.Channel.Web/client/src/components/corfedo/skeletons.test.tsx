import { renderToStaticMarkup } from 'react-dom/server';
import { describe, expect, it } from 'vitest';
import { Loading } from '../Primitives';
import { skeletonWidth, TableSkeleton, type Column } from './DataTable';

const columns: Column<unknown>[] = [
  { header: 'Name', primary: true, cell: () => null },
  { header: 'Status', width: '10rem', cell: () => null },
  { header: 'Builds', type: 'number', cell: () => null },
  { header: 'Actions', type: 'actions', cell: () => null },
];

describe('table skeleton', () => {
  it('keeps the table’s header and column widths', () => {
    const html = renderToStaticMarkup(<TableSkeleton columns={columns} rows={2} />);
    expect(html).toContain('<th scope="col" style="width:10rem"');
    expect(html).toContain('--table-min:calc(10rem + 12rem)');
    expect(html.match(/<tr /g)).toHaveLength(2);
    expect(html.match(/data-slot="skeleton"/g)).toHaveLength(8);
  });
  it('sizes bars by column type, varying names from row to row', () => {
    expect(skeletonWidth(columns[2], 0)).toBe('2.5rem');
    expect(skeletonWidth(columns[3], 0)).toBe('1.5rem');
    expect(skeletonWidth(columns[0], 0)).not.toBe(skeletonWidth(columns[0], 1));
    expect(parseFloat(skeletonWidth(columns[0], 0))).toBeGreaterThan(parseFloat(skeletonWidth(columns[1], 0)));
  });
});

describe('loading', () => {
  it('hides a skeleton from assistive technology, keeps the status for it and marks the section busy', () => {
    const html = renderToStaticMarkup(<Loading skeleton={<TableSkeleton columns={columns} rows={1} />}>Loading builds…</Loading>);
    expect(html).toMatch(/^<div aria-busy="true" class="appear-late">/);
    expect(html).toContain('<p role="status" class="sr-only">Loading builds…</p><div aria-hidden="true">');
  });
  it('shows a status line without a skeleton', () => {
    expect(renderToStaticMarkup(<Loading>Loading builds…</Loading>)).toContain('role="status"');
  });
});
