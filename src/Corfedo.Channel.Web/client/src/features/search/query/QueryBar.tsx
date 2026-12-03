import { useEffect, useId, useImperativeHandle, useMemo, useRef, useState, type Ref } from 'react';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { ChevronDownIcon, SearchIcon } from 'lucide-react';
import { useSecurityScope } from '../../../app/context';
import { useWriteAction } from '../../../app/writeAction';
import { browserScopeNames } from '../../../api/generated';
import { responseData } from '../../../api/http';
import { searchSource } from '../data/source';
import type { HistoryEntry } from '../model';
import { nameParts } from '../repositories';
import { completionsAt, wordAt, type CompletionGroup } from './completions';
import { hasOption, repositoryValue, withOption, type ToggleOption } from './edit';
import type { UnitName } from './folding';
import { matchingEntries, useSearchHistory } from './History';
import { QueryEditor, type MenuKey, type QueryEditorHandle } from './QueryEditor';
import { Kbd, optionId, QueryMenu, type MenuOption } from './QueryMenu';
import { readQuery } from './syntax';
import { SyntaxTips } from './SyntaxHelp';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';

/** Typing settles this long before repository names are looked up. */
const settle = 150;
const recentLimit = 8;

const matchCase: ToggleOption = { name: 'case', value: 'yes' };
const regularExpression: ToggleOption = { name: 'patterntype', value: 'regexp' };

/**
 * The query field: the editor, the Match case and Regular expression toggles, the chevron that
 * opens the query menu, and "Enter to search" while the text differs from the submitted query. The menu also opens while typing. The
 * query text alone decides how it runs: a toggle writes its option into the text and shows whether the text has it.
 */
export function QueryBar({
  editor,
  value,
  invalid,
  errorId,
  repositories,
  unitName,
  onSubmit,
  onAsk,
  onHistory,
}: {
  editor: Ref<QueryEditorHandle>;
  /** The submitted query. */
  value: string;
  /** The Gateway rejected the submitted query. */
  invalid: boolean;
  errorId?: string;
  /** The searchable repositories, for the placeholder and the submit row. */
  repositories?: number;
  unitName: UnitName;
  onSubmit: (text: string) => void;
  /** Shift+Enter: asks Corfedo with the editor's text. */
  onAsk: (text: string) => void;
  onHistory: (entry: HistoryEntry) => void;
}) {
  const write = useWriteAction();
  const scope = useSecurityScope();
  const menuId = useId();
  const inner = useRef<QueryEditorHandle>(null);
  useImperativeHandle(
    editor,
    () => ({
      focus: () => inner.current?.focus(),
      text: () => inner.current?.text() ?? '',
      insert: (text) => inner.current?.insert(text),
      replace: (text) => inner.current?.replace(text),
      apply: (from, to, text) => inner.current?.apply(from, to, text),
    }),
    [],
  );
  const [draft, setDraft] = useState({ text: value, cursor: value.length });
  useEffect(() => setDraft({ text: value, cursor: value.length }), [value]);
  const [open, setOpen] = useState(false);
  const [explicit, setExplicit] = useState(false);
  const [active, setActive] = useState<number>();
  const [tips, setTips] = useState(false);
  const history = useSearchHistory(open);

  // Completions for the word at the cursor; a newer word cancels the previous lookup.
  const [completions, setCompletions] = useState<CompletionGroup>();
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    if (!open) {
      setCompletions(undefined);
      return;
    }
    const controller = new AbortController();
    completionsAt(
      draft.text,
      draft.cursor,
      explicit,
      (field, prefix, signal) => searchSource.complete(scope, field, prefix, signal),
      controller.signal,
    )
      .then((group) => {
        if (!controller.signal.aborted) {
          setCompletions(group);
          setFailed(false);
        }
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setCompletions(undefined);
          setFailed(true);
        }
      });
    return () => controller.abort();
  }, [open, explicit, draft.text, draft.cursor, scope]);

  // Repositories whose names start with a plain word at the cursor.
  const word = wordAt(draft.text, draft.cursor);
  const plain = /^[\w.-]{2,}$/.test(word.before) ? word.before : '';
  const [prefix, setPrefix] = useState('');
  useEffect(() => {
    const timer = window.setTimeout(() => setPrefix(plain), settle);
    return () => window.clearTimeout(timer);
  }, [plain]);
  const names = useQuery({
    queryKey: [...scope.key, 'scope-names', 'Repositories', prefix] as const,
    enabled: open && !!prefix && prefix === plain,
    placeholderData: keepPreviousData,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserScopeNames({ client: scope.client, signal, query: { prefix, target: 'Repositories', limit: 5 } })),
        signal,
      ),
  });

  const text = draft.text.trim();
  const options = useMemo<MenuOption[]>(() => {
    const found = plain && names.data && prefix === plain ? names.data.matches.map((match) => match.name) : [];
    return [
      ...(text ? [{ kind: 'submit', text } as const, { kind: 'ask', text } as const] : []),
      ...(completions?.items ?? []).map((completion) => ({ kind: 'completion', completion }) as const),
      ...matchingEntries(history.entries, draft.text, recentLimit).map((entry) => ({ kind: 'recent', entry }) as const),
      ...found.map((name) => {
        const parts = nameParts(name);
        return {
          kind: 'repository',
          name,
          label: parts.name,
          owner: parts.owner,
          provider: parts.provider,
          from: word.from,
          to: word.to,
        } as const;
      }),
    ];
  }, [text, completions, history.entries, draft.text, plain, prefix, names.data, word.from, word.to]);
  useEffect(() => setActive(undefined), [options.length, draft.text]);

  const close = () => {
    setOpen(false);
    setExplicit(false);
    setActive(undefined);
  };
  const submit = (query: string) => {
    close();
    onSubmit(query);
  };
  const activate = (index: number) => {
    const option = options[index];
    if (!option) return;
    if (option.kind === 'submit') submit(option.text);
    else if (option.kind === 'ask') {
      close();
      onAsk(option.text);
    } else if (option.kind === 'recent') {
      close();
      onHistory(option.entry);
    } else if (option.kind === 'completion') {
      setActive(undefined);
      inner.current?.apply(option.completion.from, option.completion.to, option.completion.insert);
    } else {
      setActive(undefined);
      inner.current?.apply(option.from, option.to, `repo:${repositoryValue(option.name)} `);
    }
  };
  const menuKey = (key: MenuKey) => {
    if (key === 'Open') {
      setOpen(true);
      setExplicit(true);
      return true;
    }
    if (key === 'Escape') {
      if (!open) return false;
      close();
      return true;
    }
    if (key === 'Enter') {
      if (!open || active === undefined) return false;
      activate(active);
      return true;
    }
    if (key === 'Tab') {
      if (!open) return false;
      const first = options.findIndex((option) => option.kind === 'completion');
      if (first < 0) return false;
      activate(active !== undefined && options[active]?.kind === 'completion' ? active : first);
      return true;
    }
    if (!open) {
      setOpen(true);
      return true;
    }
    if (!options.length) return true;
    setActive((current) =>
      key === 'ArrowDown'
        ? current === undefined
          ? 0
          : (current + 1) % options.length
        : current === undefined
          ? options.length - 1
          : (current - 1 + options.length) % options.length,
    );
    return true;
  };

  const tokens = useMemo(() => readQuery(draft.text), [draft.text]);
  // A trailing space follows a written option, so words typed next do not join it.
  const toggle = (option: ToggleOption) => {
    const on = !hasOption(tokens, option);
    const next = withOption(draft.text, option, on);
    inner.current?.replace(on ? `${next} ` : next);
  };
  const optionToggle = (option: ToggleOption, label: string, mark: string) => {
    const pressed = hasOption(tokens, option);
    return (
      <Button
        variant="ghost"
        size="icon-sm"
        aria-label={label}
        title={label}
        aria-pressed={pressed}
        onMouseDown={(event) => event.preventDefault()}
        onClick={() => toggle(option)}
        className={cn(
          'font-mono text-xs font-medium max-sm:hidden pointer-coarse:size-10',
          pressed ? 'bg-selected text-primary-accent ring-1 ring-primary-accent ring-inset' : 'text-muted-foreground',
        )}
      >
        <span aria-hidden="true">{mark}</span>
      </Button>
    );
  };

  const edited = !!text && text !== value;
  const shown = open && (options.length > 0 || failed || !!completions?.empty);
  return (
    <div className="relative min-w-0 flex-1">
      <div
        className={cn(
          'flex min-h-10 min-w-0 items-start gap-2 rounded-lg border border-input bg-card pr-1 pl-3 transition-colors duration-150 ease-out',
          'has-[[data-query-editor]:focus-visible]:outline-2 has-[[data-query-editor]:focus-visible]:outline-offset-2 has-[[data-query-editor]:focus-visible]:outline-ring',
          invalid && 'border-danger',
          'pointer-coarse:min-h-11',
        )}
      >
        <SearchIcon className="mt-3 size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        <QueryEditor
          ref={inner}
          value={value}
          describedBy={errorId}
          unitName={unitName}
          placeholderText={
            repositories
              ? `Search code in ${repositories.toLocaleString('en-US')} ${repositories === 1 ? 'repository' : 'repositories'}`
              : 'Search code'
          }
          menuId={shown ? menuId : undefined}
          activeOption={shown && active !== undefined ? optionId(menuId, active) : undefined}
          onSubmit={submit}
          onAsk={(text) => {
            close();
            onAsk(text);
          }}
          onMenuKey={menuKey}
          onBlur={close}
          onChange={(next, cursor, typed) => {
            setDraft({ text: next, cursor });
            if (typed) setOpen(true);
          }}
        />
        {/* 6 px top padding centers the 28 px controls on the first 40 px line; they stay there when the query wraps. */}
        <div className="flex shrink-0 items-center gap-1 py-1.5 pointer-coarse:py-0.5">
          {edited && (
            <span className="text-xs whitespace-nowrap text-muted-foreground max-sm:hidden">
              <Kbd>Enter</Kbd> to search
            </span>
          )}
          {optionToggle(matchCase, 'Match case', 'Aa')}
          {optionToggle(regularExpression, 'Regular expression', '.*')}
          <Button
            variant="ghost"
            size="icon-sm"
            className="text-muted-foreground pointer-coarse:size-10"
            aria-label={open ? 'Close suggestions' : 'Show suggestions'}
            aria-expanded={shown}
            title={open ? 'Close suggestions' : 'Show suggestions'}
            onMouseDown={(event) => event.preventDefault()}
            onClick={() => {
              if (open) close();
              else {
                setOpen(true);
                inner.current?.focus();
              }
            }}
          >
            <ChevronDownIcon className={cn('transition-transform duration-150', open && 'rotate-180')} />
          </Button>
        </div>
      </div>
      {shown && (
        <QueryMenu
          id={menuId}
          content={{
            options,
            completionTitle: completions?.title,
            completionEmpty: completions?.empty,
            repositories: repositories ?? 0,
            failed: failed || history.failed,
          }}
          active={active}
          onActivate={activate}
          onRemove={(entry) => history.remove.mutate(entry)}
          onClear={() => history.clear.mutate()}
          clearing={history.clear.isPending}
          write={write}
          onTips={() => {
            close();
            setTips(true);
          }}
        />
      )}
      <SyntaxTips open={tips} onOpenChange={setTips} onInsert={(field) => inner.current?.insert(field)} />
    </div>
  );
}
