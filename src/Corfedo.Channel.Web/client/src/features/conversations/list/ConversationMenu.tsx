import { useState, type ReactElement } from 'react';
import type { BrowserConversationSummary } from '../../../api/generated';
import { DeleteDialog, RenameDialog } from '../thread/ThreadDialogs';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';

/** The "…" menu of a conversation row with Rename (Web conversations only) and Delete; `children` is its trigger button. */
export function ConversationMenu({ conversation, children }: { conversation: BrowserConversationSummary; children: ReactElement }) {
  const [renaming, setRenaming] = useState(false);
  const [deleting, setDeleting] = useState(false);
  return (
    <>
      <DropdownMenu>
        <DropdownMenuTrigger asChild>{children}</DropdownMenuTrigger>
        <DropdownMenuContent align="end">
          {conversation.source === 'Web' && <DropdownMenuItem onSelect={() => setRenaming(true)}>Rename</DropdownMenuItem>}
          <DropdownMenuItem variant="destructive" onSelect={() => setDeleting(true)}>
            Delete
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
      <RenameDialog open={renaming} onOpenChange={setRenaming} conversation={conversation} />
      <DeleteDialog open={deleting} onOpenChange={setDeleting} conversation={conversation} running={conversation.running} />
    </>
  );
}
