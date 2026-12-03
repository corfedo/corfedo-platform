import {
  forwardRef,
  Fragment,
  type AnchorHTMLAttributes,
  type CSSProperties,
  type KeyboardEvent,
  type MouseEvent,
  type ReactNode,
} from 'react';
import { createLink } from '@tanstack/react-router';
import { useReveal } from './Skeletons';
import { Skeleton } from '@/components/ui/skeleton';
import { cn } from '@/lib/utils';

/**
 * A column of a `DataTable`. `type` sets the cell typography: `mono` for names, paths, versions and IDs, `number` for
 * right-aligned tabular counts, `date` for muted tabular times and `actions` for right-aligned row actions (its header is
 * hidden). `primary` marks the column that names the row: it holds the `RowLink` of a navigation row and leads the row
 * when rows stack on narrow screens, where the other columns show their header as a label and `narrow: 'hide'` leaves a
 * column out, as does a cell that renders nothing. Cells stay on one line unless `wrap`; `maxWidth` caps a column whose
 * content truncates. `width` sets a column's width (a CSS length), so a paged table keeps its columns in place from page to page:
 * a table with set widths is laid out by them, the columns without one share the rest (at least 12 rem) and truncate their content.
 */
export type Column<T> = {
  header: string;
  cell: (row: T) => ReactNode;
  type?: 'text' | 'mono' | 'number' | 'date' | 'actions';
  muted?: boolean;
  primary?: boolean;
  wrap?: boolean;
  maxWidth?: 'sm' | 'md' | 'lg';
  width?: string;
  narrow?: 'hide';
};

const typeClass = {
  text: '',
  mono: 'font-mono text-code',
  number: 'text-right tabular',
  date: 'text-muted-foreground tabular',
  actions: 'w-0 text-right',
};
const widthClass = { sm: 'max-w-56', md: 'max-w-80', lg: 'max-w-96' };
const head = 'h-8 px-3 text-left text-xs font-medium text-muted-foreground whitespace-nowrap';
/** Controls inside a row keep their own clicks: they stay above a navigation row's link and do not select a preview row. */
const control = 'a, button, input, select, textarea, label, summary, [role="menuitem"]';

/** A link inside a cell to another destination than the row's own: an ID or count, styled as a link. */
export const cellLink = 'relative z-[1] link';

/**
 * A line of a cell in a column with a set `width`, or in the columns that share the rest: it truncates (pair it with a `title` holding the
 * full text) and wraps on narrow screens, where rows stack into cards and nothing hovers.
 */
export const cellLine = 'block truncate max-md:whitespace-normal';

/**
 * The link of a navigation row, placed in its primary cell: it covers the whole row, so the row is one link that opens
 * in a new tab, copies and focuses like any other, and the name keeps the foreground color.
 */
export const RowLink = createLink(
  forwardRef<HTMLAnchorElement, AnchorHTMLAttributes<HTMLAnchorElement>>(({ className, ...props }, ref) => (
    <a
      ref={ref}
      data-row-link
      {...props}
      className={cn(
        'outline-none after:absolute after:inset-0 focus-visible:after:-outline-offset-2 focus-visible:after:outline-2',
        'focus-visible:after:outline-ring',
        className,
      )}
    />
  )),
);

type Props<T> = {
  /** Names the table for assistive technology. */
  caption: string;
  columns: Column<T>[];
  /** The rows; while undefined the table shows `pending` (the query's loading or failure state). */
  rows: T[] | undefined;
  rowKey: (row: T) => string;
  pending?: ReactNode;
  /** Shown instead of the table when there are no rows. */
  empty: ReactNode;
  /** A preview row: selecting it opens the row's preview, which keeps it selected. */
  onSelect?: (row: T) => void;
  selected?: (row: T) => boolean;
  /** Why a row of a navigation or preview table opens nothing, such as data it does not have yet; the row is muted and says why on hover. */
  disabled?: (row: T) => string | undefined;
  /** A heading row before each run of rows with the same group; rows without a group get none. */
  group?: (row: T) => string | undefined;
  /** A full-width row after a row, such as "Load more" for that row's details. */
  after?: (row: T) => ReactNode;
  /** The filter bar above the table and the pager below it. */
  toolbar?: ReactNode;
  footer?: ReactNode;
  /** Caps the table's height and scrolls it inside its frame. */
  bounded?: boolean;
  /** Aligns cells to the top, for tables whose cells hold lists of varying length. */
  align?: 'middle' | 'top';
};

/**
 * The table of every collection. Rows that replace a visible loading state fade in. A row is a navigation row when its primary
 * cell holds a `RowLink`, a preview row with `onSelect`, and otherwise a plain row without hover; a `disabled` row is muted. Navigation and preview
 * rows tint on hover and press; links, buttons and fields inside them keep their own behavior. On narrow screens rows
 * stack into cards.
 */
export function DataTable<T>({
  caption,
  columns,
  rows,
  rowKey,
  pending,
  empty,
  onSelect,
  selected,
  disabled,
  group,
  after,
  toolbar,
  footer,
  bounded,
  align = 'middle',
}: Props<T>) {
  const select = (event: MouseEvent | KeyboardEvent, row: T) => {
    if (!onSelect || (event.target instanceof Element && event.target.closest(control))) return;
    if ('key' in event) {
      if (event.key !== 'Enter' && event.key !== ' ') return;
      event.preventDefault();
    }
    onSelect(row);
  };
  const span = columns.length;
  const reveal = useReveal(rows === undefined);
  const content =
    rows === undefined ? (
      pending
    ) : rows.length === 0 ? (
      <div className={cn('py-3 text-muted-foreground', reveal)}>{empty}</div>
    ) : (
      <TableFrame caption={caption} columns={columns} bounded={bounded} className={reveal}>
        <tbody className="max-md:grid max-md:gap-2">
          {rows.map((row, index) => {
            const heading = group?.(row),
              active = selected?.(row) ?? false,
              reason = disabled?.(row);
            const extra = after?.(row);
            return (
              <Fragment key={rowKey(row)}>
                {heading && heading !== (index > 0 ? group!(rows[index - 1]) : undefined) && (
                  <tr className="border-t bg-muted/50 first:border-t-0 max-md:block max-md:border-0 max-md:bg-transparent">
                    <th scope="rowgroup" colSpan={span} className={cn(head, 'h-7 max-md:block max-md:h-auto max-md:px-0 max-md:pt-2')}>
                      {heading}
                    </th>
                  </tr>
                )}
                <tr
                  title={reason}
                  aria-disabled={reason ? true : undefined}
                  tabIndex={onSelect && !reason ? 0 : undefined}
                  aria-selected={onSelect ? active : undefined}
                  data-preview-keep={onSelect ? '' : undefined}
                  onClick={onSelect && !reason ? (event) => select(event, row) : undefined}
                  onKeyDown={
                    onSelect && !reason
                      ? (event) => {
                          if (event.target === event.currentTarget) select(event, row);
                        }
                      : undefined
                  }
                  className={cn(
                    rowClass,
                    reason
                      ? 'cursor-not-allowed text-muted-foreground'
                      : onSelect
                        ? 'cursor-pointer hover:bg-accent active:bg-foreground/10'
                        : 'has-[a[data-row-link]]:hover:bg-accent has-[a[data-row-link]]:active:bg-foreground/10',
                    active && 'bg-selected shadow-[inset_2px_0_0_var(--primary-accent)] hover:bg-selected',
                  )}
                >
                  {columns.map((column) => (
                    <td key={column.header} data-label={column.header} className={cellClass(column, align)}>
                      {column.maxWidth ? (
                        <div className={cn('truncate max-md:max-w-none max-md:whitespace-normal', widthClass[column.maxWidth])}>
                          {column.cell(row)}
                        </div>
                      ) : (
                        column.cell(row)
                      )}
                    </td>
                  ))}
                </tr>
                {extra && (
                  <tr className="border-t max-md:block max-md:border-0">
                    <td colSpan={span} className="h-8 px-3 max-md:block max-md:h-auto max-md:px-0">
                      {extra}
                    </td>
                  </tr>
                )}
              </Fragment>
            );
          })}
        </tbody>
      </TableFrame>
    );
  return (
    <div className="grid gap-3">
      {toolbar}
      {content}
      {footer}
    </div>
  );
}

/** The frame, caption and header of a table, laid out by the columns' widths. */
function TableFrame<T>({
  caption,
  columns,
  bounded,
  className,
  children,
}: {
  caption: string;
  columns: Column<T>[];
  bounded?: boolean;
  className?: string;
  children: ReactNode;
}) {
  const widths = columns.flatMap((column) => (column.width ? [column.width] : []));
  return (
    <div
      className={cn(
        'overflow-x-auto rounded-lg border bg-card max-md:overflow-visible max-md:border-0 max-md:bg-transparent',
        bounded && 'max-h-[36rem] overflow-y-auto max-md:max-h-none',
        className,
      )}
    >
      <table
        style={widths.length ? ({ '--table-min': `calc(${widths.join(' + ')} + 12rem)` } as CSSProperties) : undefined}
        className={cn('w-full border-collapse max-md:block', widths.length && 'md:table-fixed md:min-w-(--table-min)')}
      >
        {caption && <caption className="sr-only">{caption}</caption>}
        <thead className="sticky top-0 z-[2] bg-muted shadow-[inset_0_-1px_0_var(--border)] max-md:sr-only">
          <tr>
            {columns.map((column) => (
              <th
                key={column.header}
                scope="col"
                style={column.width ? { width: column.width } : undefined}
                className={cn(head, column.type === 'number' || column.type === 'actions' ? 'text-right' : '')}
              >
                {column.type === 'actions' ? <span className="sr-only">{column.header}</span> : column.header}
              </th>
            ))}
          </tr>
        </thead>
        {children}
      </table>
    </div>
  );
}

const rowClass = cn(
  'relative border-t transition-colors duration-150 ease-out first:border-t-0 focus-visible:-outline-offset-2',
  'max-md:grid max-md:grid-cols-[minmax(0,1fr)_auto] max-md:gap-x-3 max-md:gap-y-1.5 max-md:rounded-lg max-md:border max-md:bg-card max-md:p-3',
);

/** The cell of a column: its typography, and its place in the card a row stacks into on narrow screens. */
function cellClass<T>(column: Column<T>, align: 'middle' | 'top') {
  return cn(
    'h-9 px-3 py-1.5',
    align === 'top' ? 'align-top' : 'align-middle',
    typeClass[column.type ?? 'text'],
    column.muted && 'text-muted-foreground',
    column.wrap ? 'whitespace-normal' : 'whitespace-nowrap',
    column.type !== 'actions' &&
      !column.primary &&
      '[&_:is(a,button):not([data-row-link])]:relative [&_:is(a,button):not([data-row-link])]:z-[1]',
    'max-md:h-auto max-md:max-w-none max-md:p-0 max-md:text-left max-md:[overflow-wrap:anywhere] max-md:empty:hidden',
    column.maxWidth && 'max-md:has-[>div:empty]:hidden',
    column.primary
      ? 'max-md:col-start-1 max-md:row-start-1 max-md:whitespace-normal'
      : column.type === 'actions'
        ? 'max-md:col-start-2 max-md:row-start-1 max-md:w-auto max-md:self-start [&_:is(a,button)]:relative [&_:is(a,button)]:z-[1]'
        : 'max-md:col-span-2 max-md:flex max-md:items-baseline max-md:gap-2 max-md:whitespace-normal max-md:before:w-28 max-md:before:shrink-0 max-md:before:font-sans max-md:before:text-xs max-md:before:text-muted-foreground max-md:before:content-[attr(data-label)]',
    column.narrow === 'hide' && 'max-md:hidden',
  );
}

/**
 * The width of a skeleton bar in a column's cell: short for counts, dates and actions, and for names and text a length that varies
 * from row to row, longest in the primary column.
 */
export function skeletonWidth<T>(column: Column<T>, index: number) {
  if (column.type === 'actions') return '1.5rem';
  if (column.type === 'number') return '2.5rem';
  if (column.type === 'date') return '5rem';
  const lengths = column.primary ? [12, 9, 14, 10, 11] : [7, 5, 8, 6, 7];
  return `${lengths[index % lengths.length]}rem`;
}

/**
 * The first load of a `DataTable` (components/corfedo/Skeletons.tsx): its frame and header with `rows` rows of bars in the columns' cells,
 * so the columns keep their widths when the rows arrive. Bars stay within a column's `maxWidth` and their cell.
 */
export function TableSkeleton<T>({
  columns,
  rows = 8,
  align = 'middle',
}: {
  columns: Column<T>[];
  rows?: number;
  align?: 'middle' | 'top';
}) {
  return (
    <TableFrame caption="" columns={columns}>
      <tbody className="max-md:grid max-md:gap-2">
        {Array.from({ length: rows }, (_, index) => (
          <tr key={index} className={rowClass}>
            {columns.map((column) => (
              <td key={column.header} data-label={column.header} className={cellClass(column, align)}>
                <Skeleton
                  className={cn('inline-block h-3 max-w-full align-middle', column.maxWidth && widthClass[column.maxWidth])}
                  style={{ width: skeletonWidth(column, index) }}
                />
              </td>
            ))}
          </tr>
        ))}
      </tbody>
    </TableFrame>
  );
}
