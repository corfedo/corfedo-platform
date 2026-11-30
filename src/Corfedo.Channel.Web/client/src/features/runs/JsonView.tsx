import { useMemo, useState } from 'react';
import { CopyButton, SyntaxBlock } from '../../components/corfedo/CodeSnippet';
import { jsonRows, type JsonRow, type JsonValue } from './jsonTable';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';

const kindLabels = {
  object: (count: number) => (count === 1 ? '1 field' : `${count} fields`),
  array: (count: number) => (count === 1 ? '1 item' : `${count} items`),
};

/**
 * A JSON object or array in a code frame titled `title`: a table of its fields, nested objects and arrays as indented tables and other
 * values in code boxes, or with Raw the indented JSON. Copy copies the indented JSON.
 */
export function JsonView({ value, title }: { value: JsonValue; title: string }) {
  const [raw, setRaw] = useState(false);
  const indented = useMemo(() => JSON.stringify(value, null, 2), [value]);
  const rows = useMemo(() => jsonRows(value), [value]);
  return (
    <figure className="min-w-0 overflow-hidden rounded-lg border border-frame-border bg-card shadow-frame">
      <figcaption className="flex h-9 items-center gap-2 border-b bg-muted pr-1 pl-3">
        <span className="min-w-0 flex-1 truncate font-mono text-code">{title}</span>
        <Button variant="ghost" size="sm" className="text-muted-foreground" aria-pressed={raw} onClick={() => setRaw(!raw)}>
          {raw ? 'Table' : 'Raw'}
        </Button>
        <CopyButton text={indented} />
      </figcaption>
      {raw ? (
        <SyntaxBlock code={indented} language="json" className="max-h-[32rem] overflow-y-auto" />
      ) : (
        <div className="max-h-[32rem] overflow-y-auto p-3">
          {rows.length > 0 ? <Rows rows={rows} /> : <Empty kind={Array.isArray(value) ? 'array' : 'object'} />}
        </div>
      )}
    </figure>
  );
}

function Rows({ rows }: { rows: JsonRow[] }) {
  return (
    <dl className="grid grid-cols-[minmax(0,max-content)_minmax(0,1fr)] gap-x-3 gap-y-1.5">
      {rows.map((row, index) => (
        <div key={index} className="col-span-2 grid grid-cols-subgrid items-start">
          <dt className="max-w-48 py-1 font-mono text-code break-all text-muted-foreground">{row.key}</dt>
          <dd className="min-w-0">
            {'rows' in row ? (
              row.rows.length === 0 ? (
                <Empty kind={row.kind} />
              ) : (
                <div className="grid gap-1.5 border-l pl-3">
                  <p className="py-1 text-xs text-muted-foreground">{kindLabels[row.kind](row.rows.length)}</p>
                  <Rows rows={row.rows} />
                </div>
              )
            ) : (
              <pre
                className={cn(
                  'max-h-80 overflow-auto rounded-md border bg-muted/50 px-2 py-1 font-mono text-code break-words whitespace-pre-wrap',
                  row.kind !== 'string' && 'text-primary-accent',
                )}
              >
                {row.text}
              </pre>
            )}
          </dd>
        </div>
      ))}
    </dl>
  );
}

function Empty({ kind }: { kind: 'object' | 'array' }) {
  return <p className="py-1 text-xs text-muted-foreground">{kind === 'array' ? 'No items' : 'No fields'}</p>;
}
