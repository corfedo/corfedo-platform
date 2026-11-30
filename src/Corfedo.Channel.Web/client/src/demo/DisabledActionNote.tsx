import { useState } from 'react';
import type { WriteNote } from '../components/corfedo/WriteButton';
import { capture } from '../app/analytics';
import { demoLinks } from './demo';
import { Popover, PopoverAnchor, PopoverContent } from '@/components/ui/popover';

/**
 * The note a click on a disabled write action opens in the public demo: saving is turned off, with links to running Corfedo and to
 * contact. `anchor` places the note at the action's element; the click reaches the note through the wrapper, since the action's own
 * click handler cancels the action.
 */
export const DisabledActionNote: WriteNote = ({ name, anchor }) => <Note name={name} anchor={anchor} />;

function Note({ name, anchor }: Parameters<WriteNote>[0]) {
  const [open, setOpen] = useState(false);
  const show = () => {
    if (!open) capture('disabled_action_clicked', { action: name });
    setOpen(true);
  };
  return (
    <Popover open={open} onOpenChange={setOpen}>
      <span data-corfedo-demo className="contents" onClick={show}>
        {anchor((element) => (
          <PopoverAnchor asChild>{element}</PopoverAnchor>
        ))}
      </span>
      <PopoverContent className="grid w-80 gap-3">
        <p>Saving is turned off in the public demo. Run Corfedo yourself to try it.</p>
        <div className="flex flex-wrap gap-x-4 gap-y-1 font-medium">
          <a
            href={demoLinks.selfHosting}
            target="_blank"
            rel="noopener"
            className="link"
            onClick={() => capture('contact_prompt_clicked', { target: 'self-hosting' })}
          >
            Run Corfedo yourself
          </a>
          <a
            href={demoLinks.contact}
            target="_blank"
            rel="noopener"
            className="link"
            onClick={() => capture('contact_prompt_clicked', { target: 'contact' })}
          >
            Contact us
          </a>
        </div>
      </PopoverContent>
    </Popover>
  );
}
