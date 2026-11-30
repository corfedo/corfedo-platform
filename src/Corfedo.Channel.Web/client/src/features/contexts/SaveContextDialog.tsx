import { useId, useState, type FormEvent } from 'react';
import { useMutation } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { browserCreateContext, type BrowserContextOwner } from '../../api/generated';
import { nameFailure, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { useReturnFocus } from '../../components/corfedo/dialogs';
import { WriteButton } from '../../components/corfedo/WriteButton';
import type { SecurityScope } from '../../app/security';
import { Failure } from '../../components/Primitives';
import { Field } from '../connect/ApiKeyForm';
import { searchSource } from '../search/data/source';
import { maximumRepositories, scopeListing } from './model';
import { refreshContexts } from './queries';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { Textarea } from '@/components/ui/textarea';

/** The IDs of the repositories the query's scope includes, from its repository listing, page by page. */
export async function includedRepositories(scope: SecurityScope, query: string, signal: AbortSignal) {
  const ids: string[] = [];
  let continuation: string | undefined;
  do {
    const response = await searchSource.search(scope, { query: scopeListing(query), continuation, recordHistory: false }, signal);
    if (!response.ok) throw new Error('The repositories of this search could not be listed.');
    ids.push(...response.page.results.map((result) => result.repositoryId));
    if (ids.length > maximumRepositories)
      throw new Error(`A context holds at most ${maximumRepositories.toLocaleString('en-US')} repositories.`);
    continuation = response.page.continuation;
  } while (continuation);
  return [...new Set(ids)];
}

/** Saves the repositories a search's scope includes as a new context. The query stays as it is. */
export function SaveContextDialog({ query, onClose }: { query: string; onClose: () => void }) {
  const scope = useSecurityScope();
  const id = useId();
  useReturnFocus();
  const write = useWriteAction();
  const manager = offered(useWriteAction('WorkspaceContextsWrite'));
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [owner, setOwner] = useState<BrowserContextOwner>('Personal');
  const save = useMutation({
    mutationFn: () =>
      scope.run(async (signal) => {
        const repositoryIds = await includedRepositories(scope, query, signal);
        return responseData(
          browserCreateContext({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: { name: name.trim(), description: description.trim() || null, owner, repositoryIds },
          }),
        );
      }),
    onSuccess: () => refreshContexts(scope),
  });
  const submit = (event: FormEvent) => {
    event.preventDefault();
    if (name.trim()) save.mutate();
  };
  const failure = nameFailure(save.error);
  const saved = save.data;
  const base = saved?.owner === 'Workspace' ? '/settings/contexts' : '/account/contexts';
  return (
    <Dialog
      open
      onOpenChange={(open) => {
        if (!open && !save.isPending) onClose();
      }}
    >
      <DialogContent>
        {saved ? (
          <>
            <DialogHeader>
              <DialogTitle>Saved “{saved.name}”</DialogTitle>
              <DialogDescription>Search it with the context filter or pick it in Sources.</DialogDescription>
            </DialogHeader>
            <DialogFooter>
              <Button type="button" variant="outline" onClick={onClose}>
                Close
              </Button>
              <Button asChild>
                <Link to={`${base}/$contextId`} params={{ contextId: saved.contextId }}>
                  Open
                </Link>
              </Button>
            </DialogFooter>
          </>
        ) : (
          <form noValidate onSubmit={submit} className="grid gap-4">
            <DialogHeader>
              <DialogTitle>Save as context</DialogTitle>
              <DialogDescription>Saves the repositories this search includes. Your search stays as it is.</DialogDescription>
            </DialogHeader>
            <Field id={`${id}-name`} label="Name" error={failure.name}>
              <Input
                id={`${id}-name`}
                value={name}
                onChange={(event) => setName(event.target.value)}
                maxLength={200}
                autoComplete="off"
                aria-invalid={!!failure.name}
              />
            </Field>
            <Field id={`${id}-description`} label="Description (optional)">
              <Textarea
                id={`${id}-description`}
                value={description}
                onChange={(event) => setDescription(event.target.value)}
                maxLength={500}
                rows={2}
              />
            </Field>
            {manager && (
              <RadioGroup
                value={owner}
                onValueChange={(value) => setOwner(value as BrowserContextOwner)}
                aria-label="Owner"
                className="flex flex-wrap gap-x-6 gap-y-2"
              >
                <div className="flex items-center gap-2">
                  <RadioGroupItem id={`${id}-personal`} value="Personal" />
                  <Label htmlFor={`${id}-personal`} className="font-normal">
                    Your context
                  </Label>
                </div>
                <div className="flex items-center gap-2">
                  <RadioGroupItem id={`${id}-workspace`} value="Workspace" />
                  <Label htmlFor={`${id}-workspace`} className="font-normal">
                    Workspace context
                  </Label>
                </div>
              </RadioGroup>
            )}
            {failure.other != null && <Failure className="my-0" error={failure.other} title="The context was not saved" />}
            <DialogFooter>
              <Button type="button" variant="outline" disabled={save.isPending} onClick={onClose}>
                Cancel
              </Button>
              <WriteButton action={write} type="submit" disabled={save.isPending || !name.trim()}>
                {save.isPending ? 'Saving…' : 'Save context'}
              </WriteButton>
            </DialogFooter>
          </form>
        )}
      </DialogContent>
    </Dialog>
  );
}
