import { useEffect, type ReactNode } from 'react';
import { HistoryIcon, SearchIcon, XIcon } from 'lucide-react';
import { CorfedoMark } from '../../../components/corfedo/brand/CorfedoMark';
import type { WriteAction } from '../../../app/writeAction';
import { capture } from '../../../app/analytics';
import { ago } from '../../../lib/time';
import { LanguageIcon } from '../../../lib/code-icons/CodeIcons';
import { ForgeIcon } from '../../repositories/parts';
import type { HistoryEntry } from '../model';
import type { QueryCompletion } from './completions';
import { Highlighted } from './Highlighted';
import { cn } from '@/lib/utils';

/** One option of the query menu, in the order the arrow keys move through them. */
export type MenuOption =
  | { kind: 'submit'; text: string }
  | { kind: 'ask'; text: string }
  | { kind: 'completion'; completion: QueryCompletion }
  | { kind: 'recent'; entry: HistoryEntry }
  | { kind: 'repository'; name: string; label: string; owner: string; provider?: string; from: number; to: number };

export type MenuContent = {
  options: MenuOption[];
  completionTitle?: string;
  // Shown under the completion title, in place of completions, when the field has no matching value.
  completionEmpty?: string;
  repositories: number;
  failed: boolean;
};

export const optionId = (menu: string, index: number) => `${menu}-option-${index}`;
/** A key name, as in the query menu's hints. */
export const Kbd = ({ children }: { children: ReactNode }) => (
  <kbd className="rounded-xs border bg-muted px-1 font-mono text-xs text-muted-foreground">{children}</kbd>
);

/**
 * The query menu: the submit row, Ask, filters or values for the word at the cursor,
 * recent searches and repositories matching the word, then syntax tips and the key hints. Focus stays in the editor, which moves
 * through the options; pressing on the menu keeps it there. Until the user moves, the submit row is tinted, because Enter runs it.
 * Removing and clearing recent searches follow `write`: disabled with a reason, they name it on hover and take no action.
 */
export function QueryMenu({
  id,
  content,
  active,
  onActivate,
  onRemove,
  onClear,
  onTips,
  clearing,
  write,
}: {
  id: string;
  content: MenuContent;
  active?: number;
  onActivate: (index: number) => void;
  onRemove: (entry: HistoryEntry) => void;
  onClear: () => void;
  onTips: () => void;
  clearing: boolean;
  write: WriteAction;
}) {
  // The menu keeps focus in the editor, so a disabled action names its reason in its title rather than in a note.
  const blocked = (action: string, run: () => void) =>
    write.reason === undefined ? run : () => capture('disabled_action_clicked', { action });
  const { options } = content;
  // The list scrolls on its own, so the option the arrow keys reach is brought into view.
  useEffect(() => {
    if (active !== undefined) document.getElementById(optionId(id, active))?.scrollIntoView({ block: 'nearest' });
  }, [id, active]);
  const row = (index: number, children: ReactNode, end?: ReactNode, className?: string) => (
    <div
      key={index}
      id={optionId(id, index)}
      role="option"
      aria-selected={active === index}
      onClick={() => onActivate(index)}
      className={cn(
        'group/option flex min-h-9 cursor-default items-center gap-2 rounded-md px-2 py-1 pointer-coarse:min-h-10',
        active === index ? 'bg-selected' : active === undefined && options[index].kind === 'submit' ? 'bg-accent' : 'hover:bg-accent',
        className,
      )}
    >
      {children}
      {end && <span className="ml-auto flex shrink-0 items-center gap-2 pl-3 text-xs text-muted-foreground">{end}</span>}
    </div>
  );
  const heading = (text: string) => (
    <div role="presentation" className="px-2 pt-2 pb-0.5 text-xs font-medium text-muted-foreground">
      {text}
    </div>
  );
  const firstCompletion = options.findIndex((option) => option.kind === 'completion');
  const firstRecent = options.findIndex((option) => option.kind === 'recent');
  const firstRepository = options.findIndex((option) => option.kind === 'repository');
  const recent = options.some((option) => option.kind === 'recent');
  // The empty completion group is not an option: it sits where the completions would, after the submit and Ask rows.
  const after = options.findIndex((option) => option.kind !== 'submit' && option.kind !== 'ask');
  const emptyAt = !content.completionEmpty ? -1 : after < 0 ? options.length : after;
  const empty = (
    <>
      {content.completionTitle && heading(content.completionTitle)}
      <div role="presentation" className="px-2 py-1.5 text-sm text-muted-foreground">
        {content.completionEmpty}
      </div>
    </>
  );
  return (
    <div
      onMouseDown={(event) => event.preventDefault()}
      className="absolute inset-x-0 top-full z-40 mt-1 grid overflow-hidden rounded-lg border bg-popover text-popover-foreground shadow-lg"
    >
      <div
        id={id}
        role="listbox"
        aria-label="Search suggestions"
        className="grid max-h-[min(28rem,60vh)] overflow-y-auto p-1 scrollbar-thin"
      >
        {options.map((option, index) => (
          <OptionGroup
            key={index}
            empty={index === emptyAt ? empty : undefined}
            heading={
              index === firstCompletion && content.completionTitle
                ? heading(content.completionTitle)
                : index === firstRecent
                  ? heading('Recent')
                  : index === firstRepository
                    ? heading('Repositories')
                    : undefined
            }
          >
            {option.kind === 'submit'
              ? row(
                  index,
                  <>
                    <SearchIcon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
                    <span className="min-w-0 truncate font-mono text-code">
                      <Highlighted text={option.text} />
                    </span>
                  </>,
                  <>
                    {content.repositories > 0 &&
                      `Search ${content.repositories.toLocaleString('en-US')} ${content.repositories === 1 ? 'repository' : 'repositories'}`}
                    <Kbd>Enter</Kbd>
                  </>,
                )
              : option.kind === 'ask'
                ? row(
                    index,
                    <>
                      <CorfedoMark className="size-4 text-primary-accent" />
                      <span className="min-w-0 truncate">Ask Corfedo about “{option.text}”</span>
                    </>,
                    <Kbd>Shift+Enter</Kbd>,
                  )
                : option.kind === 'completion'
                  ? row(
                      index,
                      <>
                        {option.completion.language && <LanguageIcon language={option.completion.language} />}
                        <span
                          className={cn(
                            'min-w-0 shrink-0 truncate font-mono text-code',
                            option.completion.field && 'text-[color:var(--syntax-keyword)]',
                          )}
                        >
                          {option.completion.label}
                        </span>
                        {option.completion.detail && (
                          <span className="min-w-0 truncate pl-4 text-muted-foreground">{option.completion.detail}</span>
                        )}
                      </>,
                      index === firstCompletion && <Kbd>Tab</Kbd>,
                    )
                  : option.kind === 'recent'
                    ? row(
                        index,
                        <>
                          <HistoryIcon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
                          <span className="min-w-0 truncate font-mono text-code">
                            <Highlighted text={option.entry.query} />
                          </span>
                        </>,
                        <>
                          <span className="tabular">{ago(option.entry.submittedAt)}</span>
                          <button
                            type="button"
                            aria-label={`Remove ${option.entry.query} from recent searches`}
                            title={write.reason ?? 'Remove'}
                            aria-disabled={write.reason !== undefined || undefined}
                            onClick={(event) => {
                              event.stopPropagation();
                              blocked('Remove from recent searches', () => onRemove(option.entry))();
                            }}
                            className="grid size-6 place-items-center rounded-sm hover:bg-accent hover:text-foreground pointer-fine:not-group-hover/option:opacity-0 pointer-coarse:size-10"
                          >
                            <XIcon className="size-3.5" aria-hidden="true" />
                          </button>
                        </>,
                      )
                    : row(
                        index,
                        <>
                          <ForgeIcon provider={option.provider ?? ''} className="size-4" />
                          <span className="min-w-0 truncate font-mono text-code">
                            {option.owner && <span className="text-muted-foreground">{option.owner}/</span>}
                            {option.label}
                          </span>
                        </>,
                        'Search in repository',
                      )}
          </OptionGroup>
        ))}
        {emptyAt === options.length && empty}
        {recent && (
          <button
            type="button"
            onClick={blocked('Clear history', onClear)}
            disabled={clearing}
            title={write.reason}
            aria-disabled={write.reason !== undefined || undefined}
            className="h-8 w-fit rounded-md px-2 text-left text-xs text-muted-foreground hover:bg-accent hover:text-foreground pointer-coarse:h-10"
          >
            {clearing ? 'Clearing…' : 'Clear history'}
          </button>
        )}
        {content.failed && (
          <p className="px-2 py-1 text-xs text-danger" role="alert">
            Suggestions could not be loaded.
          </p>
        )}
      </div>
      <div className="flex flex-wrap items-center gap-x-4 gap-y-1 border-t px-3 py-2 text-xs text-muted-foreground">
        <button type="button" onClick={onTips} className="font-medium link">
          Search syntax tips
        </button>
        <span className="ml-auto flex items-center gap-1 pointer-coarse:hidden">
          <Kbd>↑</Kbd>
          <Kbd>↓</Kbd> move · <Kbd>Tab</Kbd> complete · <Kbd>Esc</Kbd> close
        </span>
      </div>
    </div>
  );
}

function OptionGroup({ empty, heading, children }: { empty?: ReactNode; heading?: ReactNode; children: ReactNode }) {
  return (
    <>
      {empty}
      {heading}
      {children}
    </>
  );
}
