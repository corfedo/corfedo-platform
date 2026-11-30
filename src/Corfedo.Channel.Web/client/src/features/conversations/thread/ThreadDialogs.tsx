import { useState } from 'react';
import { useNavigate, useParams } from '@tanstack/react-router';
import type { BrowserConversationSummary } from '../../../api/generated';
import { revisionChanged } from '../../../api/http';
import { useSecurityScope } from '../../../app/context';
import { ConfirmDialog } from '../../../components/corfedo/ConfirmDialog';
import { conversationKeys, deleteConversation, renameConversation } from '../data/queries';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';

/** Titles are at most this long (`RenameConversationRequest`). */
const maximumTitleLength = 200;

/**
 * Renames the conversation at the revision shown, then refreshes the conversation lists and the thread; a rename
 * elsewhere in between conflicts and is reported.
 */
export function RenameDialog({
  open,
  onOpenChange,
  conversation,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  conversation: BrowserConversationSummary;
}) {
  const scope = useSecurityScope();
  const [title, setTitle] = useState(conversation.title);
  const [error, setError] = useState<string>();
  const [saving, setSaving] = useState(false);
  const save = async () => {
    setSaving(true);
    setError(undefined);
    try {
      await renameConversation(scope, conversation.conversationId, title.trim(), conversation.revision);
      await Promise.all([
        scope.queries.invalidateQueries({ queryKey: conversationKeys.lists(scope) }),
        scope.queries.invalidateQueries({ queryKey: conversationKeys.thread(scope, conversation.conversationId) }),
      ]);
      onOpenChange(false);
    } catch (failure) {
      if (scope.signal.aborted) return;
      setError(
        revisionChanged(failure)
          ? 'The conversation changed meanwhile. Close this dialog and try again.'
          : failure instanceof Error
            ? failure.message
            : 'The conversation could not be renamed.',
      );
    } finally {
      setSaving(false);
    }
  };
  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (next) {
          setTitle(conversation.title);
          setError(undefined);
        }
        onOpenChange(next);
      }}
    >
      <DialogContent>
        <form
          className="grid gap-4"
          onSubmit={(event) => {
            event.preventDefault();
            void save();
          }}
        >
          <DialogHeader>
            <DialogTitle>Rename conversation</DialogTitle>
          </DialogHeader>
          <div className="grid gap-2">
            <Label htmlFor="conversation-title">Title</Label>
            <Input
              id="conversation-title"
              value={title}
              maxLength={maximumTitleLength}
              onChange={(event) => setTitle(event.target.value)}
              autoFocus
            />
          </div>
          {error && (
            <p role="alert" className="text-sm text-destructive">
              {error}
            </p>
          )}
          <DialogFooter>
            <Button type="button" variant="outline" onClick={() => onOpenChange(false)}>
              Cancel
            </Button>
            <Button type="submit" disabled={saving || !title.trim() || title.trim() === conversation.title}>
              Rename
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}

/**
 * Deletes the conversation after confirmation, which also stops an answer in progress. When the conversation is the one
 * open, the page returns to a new conversation.
 */
export function DeleteDialog({
  open,
  onOpenChange,
  conversation,
  running,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  conversation: BrowserConversationSummary;
  running: boolean;
}) {
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const shown = useParams({ strict: false }).threadId === conversation.conversationId;
  const [error, setError] = useState<unknown>();
  const [deleting, setDeleting] = useState(false);
  const remove = async () => {
    setDeleting(true);
    setError(undefined);
    try {
      await deleteConversation(scope, conversation.conversationId);
      scope.queries.removeQueries({ queryKey: conversationKeys.thread(scope, conversation.conversationId) });
      void scope.queries.invalidateQueries({ queryKey: conversationKeys.lists(scope) });
      onOpenChange(false);
      if (shown) void navigate({ to: '/' });
    } catch (failure) {
      if (!scope.signal.aborted) setError(failure);
    } finally {
      setDeleting(false);
    }
  };
  if (!open) return null;
  return (
    <ConfirmDialog
      title="Delete this conversation?"
      description={
        <p>
          “{conversation.title}” is removed for you{running ? ', and the answer in progress stops' : ''}. This cannot be undone.
          {conversation.source === 'Slack' &&
            ' The Slack messages stay, and your next message in that Slack thread starts a new conversation.'}
          {conversation.source === 'Teams' &&
            ' The Teams messages stay, and your next message in that Teams chat starts a new conversation.'}
        </p>
      }
      action="Delete"
      pendingAction="Deleting…"
      destructive
      pending={deleting}
      error={error}
      errorTitle="The conversation was not deleted"
      onConfirm={() => void remove()}
      onClose={() => {
        setError(undefined);
        onOpenChange(false);
      }}
    />
  );
}
