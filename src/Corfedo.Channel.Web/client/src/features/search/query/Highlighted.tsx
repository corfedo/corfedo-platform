import type { ReactNode } from 'react';
import { highlights, readQuery } from './syntax';

const colors = {
  field: 'text-[color:var(--syntax-keyword)]',
  value: '',
  operator: 'font-semibold text-[color:var(--syntax-function)]',
  phrase: 'text-[color:var(--syntax-string)]',
  regex: 'text-[color:var(--syntax-constant)]',
  paren: 'text-muted-foreground',
  invalid: '',
};

/** Query text with the editor's syntax colors: field names, operators, phrases and patterns. */
export function Highlighted({ text }: { text: string }) {
  const parts: ReactNode[] = [];
  let at = 0;
  for (const [index, span] of highlights(readQuery(text)).entries()) {
    if (span.from > at) parts.push(text.slice(at, span.from));
    parts.push(
      <span key={index} className={colors[span.style] || undefined}>
        {text.slice(span.from, span.to)}
      </span>,
    );
    at = span.to;
  }
  if (at < text.length) parts.push(text.slice(at));
  return <>{parts}</>;
}
