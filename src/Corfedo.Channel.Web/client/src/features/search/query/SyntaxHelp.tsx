import { queryFields } from './completions';
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from '@/components/ui/dialog';

const operators = [
  { syntax: 'retry policy', meaning: 'Files that use the words, best match first' },
  { syntax: '"exact phrase"', meaning: 'The phrase exactly as typed' },
  { syntax: '/retry_\\w+/', meaning: 'A pattern' },
  { syntax: 'a OR b, NOT c, ( )', meaning: 'Combine conditions' },
  { syntax: '-file:tests, -"phrase"', meaning: 'Exclude a filter, phrase or pattern' },
];

/**
 * Search syntax tips, opened from the query menu and the landing's All filters: words find the best matching files, quotes and slashes
 * match exactly, and uppercase AND, OR and NOT combine conditions. Each filter inserts itself into the query.
 */
export function SyntaxTips({
  open,
  onOpenChange,
  onInsert,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  onInsert: (text: string) => void;
}) {
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="max-h-[min(40rem,85vh)] overflow-y-auto sm:max-w-2xl">
        <DialogHeader>
          <DialogTitle>Search syntax tips</DialogTitle>
          <DialogDescription>
            Words find the files that best match them. A quoted phrase or a pattern matches exactly. Uppercase AND, OR and NOT combine
            conditions. Type a filter name and press Tab to complete it.
          </DialogDescription>
        </DialogHeader>
        <section className="grid gap-1">
          <h3 className="text-xs font-medium text-muted-foreground">Match</h3>
          <dl className="grid grid-cols-[minmax(0,auto)_1fr] gap-x-4 gap-y-1">
            {operators.map((operator) => (
              <div key={operator.syntax} className="contents">
                <dt className="font-mono text-code">{operator.syntax}</dt>
                <dd className="text-muted-foreground">{operator.meaning}</dd>
              </div>
            ))}
          </dl>
        </section>
        <section className="grid gap-1">
          <h3 className="text-xs font-medium text-muted-foreground">Filters</h3>
          <ul className="grid grid-cols-[repeat(auto-fill,minmax(13rem,1fr))] gap-x-2">
            {queryFields.map((field) => (
              <li key={field.name}>
                <button
                  type="button"
                  onClick={() => {
                    onOpenChange(false);
                    onInsert(field.name);
                  }}
                  title={`${field.name} ${field.detail}`}
                  className="flex h-7 w-full min-w-0 items-center gap-2 rounded-md px-1.5 text-left hover:bg-accent pointer-coarse:h-10"
                >
                  <code className="shrink-0 text-code text-[color:var(--syntax-keyword)]">{field.name}</code>
                  <span className="truncate text-muted-foreground">{field.detail}</span>
                </button>
              </li>
            ))}
          </ul>
        </section>
      </DialogContent>
    </Dialog>
  );
}
