import { useId, useState } from 'react';
import { CheckIcon } from 'lucide-react';
import type { BrowserGroupRepositoryRole } from '../../api/generated';
import { Field } from '../connect/ApiKeyForm';
import { repositoryCapabilities, repositoryRoleHints, repositoryRoleLabels, repositoryRoles } from './roles';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';

/** The choice of a repository role, with what the chosen role allows and "Compare roles" below it. */
export function RepositoryRoleField({
  role,
  onChange,
}: {
  role: BrowserGroupRepositoryRole;
  onChange: (role: BrowserGroupRepositoryRole) => void;
}) {
  const id = `${useId()}-role`;
  return (
    <div className="grid max-w-sm gap-1">
      <Field id={id} label="Role" hint={repositoryRoleHints[role]}>
        <NativeSelect
          id={id}
          value={role}
          onChange={(event) => onChange(event.target.value as BrowserGroupRepositoryRole)}
          aria-describedby={`${id}-hint`}
        >
          {repositoryRoles.map((x) => (
            <NativeSelectOption key={x} value={x}>
              {repositoryRoleLabels[x]}
            </NativeSelectOption>
          ))}
        </NativeSelect>
      </Field>
      <CompareRoles />
    </div>
  );
}

/** "Compare roles" beside a repository role choice: a table of the repository roles against what they allow. */
export function CompareRoles() {
  const [open, setOpen] = useState(false);
  return (
    <>
      <Button type="button" variant="link" size="sm" className="h-auto w-fit px-0" onClick={() => setOpen(true)}>
        Compare roles
      </Button>
      {open && (
        <Dialog open onOpenChange={setOpen}>
          <DialogContent className="sm:max-w-[40rem]">
            <DialogHeader>
              <DialogTitle>Repository roles</DialogTitle>
              <DialogDescription>What each role allows on a repository.</DialogDescription>
            </DialogHeader>
            <div className="overflow-x-auto">
              <table className="w-full border-collapse text-sm">
                <caption className="sr-only">Repository roles and what they allow</caption>
                <thead>
                  <tr className="border-b">
                    <th scope="col" className="py-2 pr-3 text-left font-medium text-muted-foreground">
                      <span className="sr-only">Permission</span>
                    </th>
                    {repositoryRoles.map((role) => (
                      <th key={role} scope="col" className="px-2 py-2 text-center font-medium">
                        {repositoryRoleLabels[role]}
                      </th>
                    ))}
                  </tr>
                </thead>
                <tbody>
                  {repositoryCapabilities.map((capability) => (
                    <tr key={capability.label} className="border-b last:border-b-0">
                      <th scope="row" className="py-2 pr-3 text-left font-normal">
                        {capability.label}
                      </th>
                      {repositoryRoles.map((role) => (
                        <td key={role} className="px-2 py-2 text-center">
                          {capability.roles.includes(role) ? (
                            <>
                              <CheckIcon className="inline size-4 text-primary-accent" aria-hidden="true" />
                              <span className="sr-only">Yes</span>
                            </>
                          ) : (
                            <span className="sr-only">No</span>
                          )}
                        </td>
                      ))}
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <DialogFooter>
              <Button type="button" variant="outline" onClick={() => setOpen(false)}>
                Close
              </Button>
            </DialogFooter>
          </DialogContent>
        </Dialog>
      )}
    </>
  );
}
