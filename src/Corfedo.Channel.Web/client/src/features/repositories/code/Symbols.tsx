import { useMemo, useState, type Ref } from 'react';
import {
  BoxIcon,
  BracesIcon,
  CodeXmlIcon,
  FunctionSquareIcon,
  HashIcon,
  LayersIcon,
  PackageIcon,
  ShapesIcon,
  TypeIcon,
  VariableIcon,
  type LucideIcon,
} from 'lucide-react';
import type { BrowserCodeSymbol, BrowserCodeSymbolKind } from '../../../api/generated';
import { Status } from '../../../components/Primitives';
import { SearchInput } from '../../../components/corfedo/SearchInput';
import { cn } from '@/lib/utils';

const kindIcons: Record<BrowserCodeSymbolKind, LucideIcon> = {
  Function: FunctionSquareIcon,
  Method: FunctionSquareIcon,
  Class: BoxIcon,
  Interface: ShapesIcon,
  Struct: BoxIcon,
  Enum: LayersIcon,
  Variable: VariableIcon,
  Constant: HashIcon,
  Type: TypeIcon,
  Module: PackageIcon,
  Trait: ShapesIcon,
  Macro: CodeXmlIcon,
  Resource: BracesIcon,
  Constructor: FunctionSquareIcon,
  Property: VariableIcon,
  Impl: BracesIcon,
};

export const symbolLine = (symbol: BrowserCodeSymbol) => Number(symbol.lines.start);

/** Nesting depth of each symbol from its parent links. */
function depths(symbols: readonly BrowserCodeSymbol[]) {
  const byId = new Map(symbols.map((symbol) => [String(symbol.id), symbol]));
  const depth = new Map<string, number>();
  const of = (symbol: BrowserCodeSymbol, guard = 0): number => {
    const id = String(symbol.id);
    if (depth.has(id)) return depth.get(id)!;
    const parent = symbol.parentId == null ? undefined : byId.get(String(symbol.parentId));
    const value = parent && guard < 16 ? of(parent, guard + 1) + 1 : 0;
    depth.set(id, value);
    return value;
  };
  symbols.forEach((symbol) => of(symbol));
  return depth;
}

/**
 * The file's symbols in source order with kind icon, name and line, filterable by name. Selecting one scrolls the file to it and
 * shows its definition range.
 */
export function Symbols({
  symbols,
  selected,
  onSelect,
  filterRef,
  truncated,
}: {
  symbols: readonly BrowserCodeSymbol[];
  selected?: string;
  onSelect: (symbol: BrowserCodeSymbol) => void;
  filterRef?: Ref<HTMLInputElement>;
  truncated: boolean;
}) {
  const [filter, setFilter] = useState('');
  const depth = useMemo(() => depths(symbols), [symbols]);
  const needle = filter.trim().toLowerCase();
  const shown = needle ? symbols.filter((symbol) => symbol.name.toLowerCase().includes(needle)) : symbols;
  return (
    <div className="flex min-h-0 flex-1 flex-col gap-2">
      <div className="px-px">
        <SearchInput
          ref={filterRef}
          type="search"
          value={filter}
          onValueChange={setFilter}
          placeholder="Filter symbols"
          aria-label="Filter symbols"
        />
      </div>
      <div className="-mx-1 min-h-0 flex-1 overflow-y-auto px-1 pb-2 scrollbar-thin">
        {symbols.length === 0 ? (
          <Status busy={false}>No symbols in this file.</Status>
        ) : shown.length === 0 ? (
          <Status busy={false}>No symbol matches.</Status>
        ) : (
          <ul aria-label="Symbols in this file">
            {shown.map((symbol) => {
              const Icon = kindIcons[symbol.kind];
              const active = String(symbol.id) === selected;
              return (
                <li key={String(symbol.id)}>
                  <button
                    type="button"
                    aria-current={active ? 'true' : undefined}
                    onClick={() => onSelect(symbol)}
                    title={`${symbol.kind} ${symbol.name}`}
                    style={{ paddingLeft: `${(needle ? 0 : (depth.get(String(symbol.id)) ?? 0)) * 0.75 + 0.5}rem` }}
                    className={cn(
                      'flex h-8 w-full min-w-0 items-center gap-2 rounded-md pr-2 text-left transition-colors duration-150 ease-out hover:bg-accent',
                      'focus-visible:-outline-offset-2 pointer-coarse:h-10',
                      active &&
                        'relative bg-selected before:absolute before:inset-y-1 before:left-0 before:w-0.5 before:rounded-full before:bg-primary-accent hover:bg-selected',
                    )}
                  >
                    <Icon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
                    <span className="sr-only">{symbol.kind} </span>
                    <span className="min-w-0 flex-1 truncate font-mono text-code">{symbol.name}</span>
                    <span className="text-xs text-muted-foreground tabular">
                      <span className="sr-only">line </span>
                      {symbolLine(symbol)}
                    </span>
                  </button>
                </li>
              );
            })}
          </ul>
        )}
        {truncated && (
          <p className="px-2 pt-2 text-xs text-muted-foreground">Showing the first {symbols.length.toLocaleString('en-US')} symbols.</p>
        )}
      </div>
    </div>
  );
}
