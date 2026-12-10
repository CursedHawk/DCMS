import { useState } from 'react';
import { useNavigate } from '@tanstack/react-router';
import { Copy, Plus } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import {
  Button, ConfirmDeleteDialog, Dialog, DialogBody, DialogContent, DialogDescription, DialogFooter, DialogHeader,
  DialogTitle, Input, Label, Select, SelectContent, SelectItem, SelectTrigger, SelectValue, toastApiError,
} from '@dcms/ui';
import { count, date } from '../../lib/format';
import { can, useMe, Perm } from '../../lib/permissions';
import {
  useCatalog, useCreateTenant, useDeleteTenant, useRenameTenant, useRestoreTenant, useTenantDirectory, useTransferTenant,
  type CatalogPick, type CreatedTenant, type TenantRow,
} from './api';

const SLUG = /^[a-z0-9]+(?:-[a-z0-9]+)*$/;

/**
 * A new workspace with no members (ADR 0043): its owner is invited by email and becomes the owner
 * by accepting, with an account they have or make then. The link is shown as well as mailed.
 */
export function CreateTenant() {
  const { t } = useTranslation();
  const me = useMe(true);
  const create = useCreateTenant();
  const navigate = useNavigate();
  const [form, setForm] = useState<{ name: string; slug: string; ownerEmail: string; solutions: CatalogPick[] } | null>(null);
  const [created, setCreated] = useState<CreatedTenant | null>(null);
  const catalog = useCatalog(!!form);
  // The newest version of each solution the catalogue has.
  const latest = (catalog.data ?? []).filter((e, i, all) => all.findIndex((o) => o.uniqueName === e.uniqueName) === i);
  if (!can(me.data, Perm.TenantsLifecycle)) return null;

  const slugOk = !!form && SLUG.test(form.slug);
  const submit = () =>
    form &&
    create.mutate(form.solutions.length > 0 ? form : { name: form.name, slug: form.slug, ownerEmail: form.ownerEmail }, {
      onSuccess: (row) => {
        setForm(null);
        setCreated(row);
      },
      onError: (e) => toastApiError(e, t),
    });

  return (
    <>
      <Button onClick={() => setForm({ name: '', slug: '', ownerEmail: '', solutions: [] })}>
        <Plus aria-hidden />
        Create workspace
      </Button>

      <Dialog open={!!form} onOpenChange={(open) => !open && setForm(null)}>
        <DialogContent>
          <DialogHeader>
            <DialogTitle>Create workspace</DialogTitle>
            <DialogDescription>
              It starts with no members. Its owner is invited by email and becomes the owner by accepting.
            </DialogDescription>
          </DialogHeader>
          {form && (
            <DialogBody className="space-y-4">
              <div className="space-y-1.5">
                <Label htmlFor="ws-name">Name</Label>
                <Input id="ws-name" value={form.name} onChange={(e) => setForm({ ...form, name: e.target.value })} />
              </div>
              <div className="space-y-1.5">
                <Label htmlFor="ws-slug">Slug</Label>
                <Input
                  id="ws-slug"
                  className="font-mono"
                  value={form.slug}
                  aria-invalid={form.slug !== '' && !slugOk}
                  onChange={(e) => setForm({ ...form, slug: e.target.value.toLowerCase() })}
                />
                <p className="text-xs text-muted-foreground">Lowercase letters, digits and hyphens. It cannot be changed later.</p>
              </div>
              <div className="space-y-1.5">
                <Label htmlFor="ws-owner">Owner’s email</Label>
                <Input id="ws-owner" type="email" value={form.ownerEmail} onChange={(e) => setForm({ ...form, ownerEmail: e.target.value })} />
              </div>
              {latest.length > 0 ? (
                <fieldset className="space-y-1.5">
                  <legend className="text-sm font-medium">Starts with solutions</legend>
                  {latest.map((e) => {
                    const on = form.solutions.some((s) => s.name === e.uniqueName);
                    return (
                      <label key={e.uniqueName} className="flex items-center gap-2 text-sm">
                        <input
                          type="checkbox"
                          checked={on}
                          onChange={() =>
                            setForm({
                              ...form,
                              solutions: on
                                ? form.solutions.filter((s) => s.name !== e.uniqueName)
                                : [...form.solutions, { name: e.uniqueName, version: e.version }],
                            })
                          }
                        />
                        {e.displayName} {e.version}
                      </label>
                    );
                  })}
                  <p className="text-xs text-muted-foreground">Installed in production, managed, once the workspace is set up.</p>
                </fieldset>
              ) : null}
            </DialogBody>
          )}
          <DialogFooter>
            <Button variant="outline" onClick={() => setForm(null)}>Cancel</Button>
            <Button disabled={!slugOk || !form?.ownerEmail.includes('@') || create.isPending} onClick={submit}>Create</Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      <Dialog open={!!created} onOpenChange={(open) => !open && setCreated(null)}>
        <DialogContent>
          <DialogHeader>
            <DialogTitle>{created?.slug} created</DialogTitle>
            <DialogDescription>
              {created?.ownerEmail} has been sent an invitation, valid until {date(created?.invitationExpiresAt ?? null)}.
              You can also pass the link on yourself.
            </DialogDescription>
          </DialogHeader>
          <DialogBody>
            <code className="block rounded-md border bg-muted/40 p-2 text-xs [overflow-wrap:anywhere]">{created?.invitationLink}</code>
          </DialogBody>
          <DialogFooter>
            <Button
              variant="outline"
              onClick={() => created && void navigator.clipboard.writeText(created.invitationLink).then(() => toast.success('Link copied'))}
            >
              <Copy aria-hidden />
              Copy link
            </Button>
            <Button onClick={() => created && void navigate({ to: '/tenants/$tenantId', params: { tenantId: created.tenantId } })}>
              Open workspace
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    </>
  );
}

/** Rename (platform:tenants:write); transfer, delete or restore (platform:tenants:lifecycle: whose it is and whether it exists). */
export function LifecycleActions({ tenant }: { tenant: TenantRow }) {
  const me = useMe(true);
  const [open, setOpen] = useState<'rename' | 'transfer' | 'delete' | null>(null);
  const mayWrite = can(me.data, Perm.TenantsWrite);
  const mayDelete = can(me.data, Perm.TenantsLifecycle);
  const restore = useRestoreTenant(tenant.tenantId);
  const { t } = useTranslation();
  const close = () => setOpen(null);

  return (
    <>
      {mayWrite && !tenant.deletionScheduledAt && (
        <Button variant="outline" size="sm" onClick={() => setOpen('rename')}>Rename</Button>
      )}
      {mayDelete && !tenant.deletionScheduledAt && (
        <Button variant="outline" size="sm" onClick={() => setOpen('transfer')}>Transfer</Button>
      )}
      {mayDelete &&
        (tenant.deletionScheduledAt ? (
          <Button
            variant="outline"
            size="sm"
            disabled={restore.isPending}
            onClick={() =>
              restore.mutate(undefined, {
                onSuccess: () => toast.success(`${tenant.slug} will not be purged. It stays suspended until resumed.`),
                onError: (e) => toastApiError(e, t),
              })
            }
          >
            Restore
          </Button>
        ) : (
          <Button variant="destructive" size="sm" onClick={() => setOpen('delete')}>Delete</Button>
        ))}

      {open === 'rename' && <RenameDialog tenant={tenant} onClose={close} />}
      {open === 'transfer' && <TransferDialog tenant={tenant} onClose={close} />}
      {open === 'delete' && <DeleteDialog tenant={tenant} onClose={close} />}
    </>
  );
}

function RenameDialog({ tenant, onClose }: { tenant: TenantRow; onClose: () => void }) {
  const { t } = useTranslation();
  const rename = useRenameTenant(tenant.tenantId);
  const [name, setName] = useState(tenant.name ?? '');
  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Rename {tenant.slug}</DialogTitle>
          <DialogDescription>The name its members see. The slug stays as it is.</DialogDescription>
        </DialogHeader>
        <DialogBody>
          <Label htmlFor="ws-rename">Name</Label>
          <Input id="ws-rename" value={name} onChange={(e) => setName(e.target.value)} />
        </DialogBody>
        <DialogFooter>
          <Button variant="outline" onClick={onClose}>Cancel</Button>
          <Button
            disabled={!name.trim() || rename.isPending}
            onClick={() => rename.mutate(name.trim(), { onSuccess: () => { toast.success('Renamed'); onClose(); }, onError: (e) => toastApiError(e, t) })}
          >
            Rename
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

function TransferDialog({ tenant, onClose }: { tenant: TenantRow; onClose: () => void }) {
  const { t } = useTranslation();
  const directory = useTenantDirectory(tenant.tenantId);
  const transfer = useTransferTenant(tenant.tenantId);
  const [userId, setUserId] = useState('');
  const members = directory.data?.members ?? [];
  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Transfer {tenant.slug}</DialogTitle>
          <DialogDescription>The member you pick becomes its only owner; the current owner keeps their other roles.</DialogDescription>
        </DialogHeader>
        <DialogBody>
          <Label htmlFor="ws-transfer">New owner</Label>
          <Select value={userId} onValueChange={setUserId}>
            <SelectTrigger id="ws-transfer"><SelectValue placeholder={members.length ? 'Pick a member' : 'No members'} /></SelectTrigger>
            <SelectContent>
              {members.map((m) => (
                <SelectItem key={m.userId} value={m.userId}>
                  {m.email}{m.roles.includes('Owner') ? ' (owner)' : ''}
                </SelectItem>
              ))}
            </SelectContent>
          </Select>
        </DialogBody>
        <DialogFooter>
          <Button variant="outline" onClick={onClose}>Cancel</Button>
          <Button
            disabled={!userId || transfer.isPending}
            onClick={() =>
              transfer.mutate(userId, {
                onSuccess: (r) => { toast.success(`${r.ownerEmail} now owns ${tenant.slug}`); onClose(); },
                onError: (e) => toastApiError(e, t),
              })
            }
          >
            Transfer
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

function DeleteDialog({ tenant, onClose }: { tenant: TenantRow; onClose: () => void }) {
  const { t } = useTranslation();
  const remove = useDeleteTenant(tenant.tenantId);
  return (
    <ConfirmDeleteDialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={`Delete ${tenant.slug}?`}
      description="Type the tenant's slug to confirm."
      confirmationValue={tenant.slug}
      confirmLabel="Delete workspace"
      pending={remove.isPending}
      consequences={[
        'It is suspended now: its members lose access and its sites stop serving.',
        `After the platform's grace period, everything in it is destroyed${tenant.sites > 0 ? `, ${count(tenant.sites)} site${tenant.sites === 1 ? '' : 's'} included` : ''}.`,
        'Until then you can restore it from this page.',
      ]}
      onConfirm={() =>
        remove.mutate(undefined, {
          onSuccess: (r) => { toast.success(`${tenant.slug} is deleted; it will be purged on ${date(r.purgeAt)}`); onClose(); },
          onError: (e) => toastApiError(e, t),
        })
      }
    />
  );
}
