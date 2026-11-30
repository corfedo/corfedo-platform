import type { RefObject } from 'react';
import { apple, paletteKeys } from './shortcuts';
import { Dialog, DialogContent, DialogHeader, DialogTitle } from '@/components/ui/dialog';

const command = apple ? '⌘' : 'Ctrl';
const sections: { title: string; keys: [string, string][] }[] = [
  {
    title: 'Everywhere',
    keys: [
      [paletteKeys, 'Search or jump to'],
      ['/', 'Focus the message or the search query'],
      ['Esc', 'Close the open menu, dialog or palette, then the preview'],
    ],
  },
  {
    title: 'Conversations',
    keys: [
      ['Enter', 'Send'],
      ['Shift Enter', 'New line'],
      ['@', 'Add context'],
    ],
  },
  { title: 'Code search', keys: [['j k', 'Next and previous result']] },
  {
    title: 'Code',
    keys: [
      [`t  ${command} P`, 'Go to file'],
      ['s', 'Symbols'],
      ['y', 'Link to the shown commit'],
    ],
  },
];

/** The keyboard shortcuts, opened from the user menu; closing it returns focus to the menu's button. */
export function ShortcutsDialog({
  open,
  onOpenChange,
  returnFocus,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  returnFocus: RefObject<HTMLElement | null>;
}) {
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent
        aria-describedby={undefined}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          returnFocus.current?.focus();
        }}
      >
        <DialogHeader>
          <DialogTitle>Keyboard shortcuts</DialogTitle>
        </DialogHeader>
        <p className="text-sm text-muted-foreground">
          Single keys such as / act outside text fields only. None act while an input method is composing text.
        </p>
        {sections.map((section) => (
          <section key={section.title} className="grid gap-1">
            <h3 className="text-sm font-medium">{section.title}</h3>
            <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 text-sm">
              {section.keys.map(([keys, action]) => (
                <div key={action} className="contents">
                  <dt>
                    <kbd className="rounded-xs border px-1 font-mono text-xs whitespace-pre">{keys}</kbd>
                  </dt>
                  <dd className="text-muted-foreground">{action}</dd>
                </div>
              ))}
            </dl>
          </section>
        ))}
      </DialogContent>
    </Dialog>
  );
}
