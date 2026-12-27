import { ArrowDown, ArrowUp, SlidersHorizontal } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  arrayMove,
  Button,
  cn,
  Dialog,
  DialogBody,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  SortableList,
  Switch,
  toastApiError,
} from '@dcms/ui';
import { NAV_GROUPS, navGroup } from './nav';
import { iconByName, navLabel, useSaveMenuLayout, type NavResponseItem } from './navApi';

/** The menu as this member wants it in this workspace: order within each section, and what is left out. */
export function CustomiseMenu({ items, collapsed }: { items: NavResponseItem[]; collapsed: boolean }) {
  const { t } = useTranslation();
  const [open, setOpen] = useState(false);
  return (
    <>
      <button
        type="button"
        onClick={() => setOpen(true)}
        className={cn(
          'flex w-full shrink-0 items-center gap-3 border-t border-sidebar-foreground/10 px-4 py-3 text-sm text-sidebar-muted',
          'hover:text-sidebar-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-sidebar-accent',
          collapsed && 'justify-center px-0',
        )}
      >
        <SlidersHorizontal className="h-4 w-4" aria-hidden />
        <span className={cn(collapsed && 'sr-only')}>{t('nav.customise.open')}</span>
      </button>
      {open ? <MenuDialog items={items} onClose={() => setOpen(false)} /> : null}
    </>
  );
}

function MenuDialog({ items, onClose }: { items: NavResponseItem[]; onClose: () => void }) {
  const { t, i18n } = useTranslation();
  const [draft, setDraft] = useState(items);
  const save = useSaveMenuLayout();
  const send = (layout: { order: string[]; hidden: string[] }) =>
    save.mutate(layout, { onSuccess: onClose, onError: (e) => toastApiError(e, t) });
  const name = (item: NavResponseItem) => navLabel(item, i18n.language, t);

  return (
    <Dialog open onOpenChange={(next) => !next && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{t('nav.customise.title')}</DialogTitle>
          <DialogDescription>{t('nav.customise.hint')}</DialogDescription>
        </DialogHeader>
        <DialogBody className="space-y-4">
          {NAV_GROUPS.map((group) => {
            const own = draft.filter((i) => navGroup(i.group) === group.id);
            if (own.length === 0) return null;
            // Sections stay whole, so only the order within each means anything.
            const move = (from: number, to: number) =>
              setDraft([...draft.filter((i) => navGroup(i.group) !== group.id), ...arrayMove(own, from, to)]);
            const label = t(group.labelKey ?? 'nav.customise.overview');
            return (
              <section key={group.id}>
                <h3 className="pb-1 text-xs font-medium text-muted-foreground">{label}</h3>
                <SortableList
                  items={own}
                  getId={(i) => i.to}
                  getLabel={name}
                  onMove={move}
                  disabled={own.length < 2}
                  aria-label={label}
                  className="divide-y rounded-lg border"
                  itemClassName="flex items-center gap-2 px-2 py-1.5"
                >
                  {(item, handle, index) => {
                    const Icon = iconByName(item.icon);
                    return (
                      <>
                        {handle}
                        <Icon className="h-4 w-4 shrink-0 text-muted-foreground" aria-hidden />
                        <span className={cn('min-w-0 flex-1 truncate text-sm', item.hidden && 'text-muted-foreground')}>{name(item)}</span>
                        <Button variant="ghost" size="icon" className="h-7 w-7" disabled={index === 0} aria-label={t('nav.customise.up', { name: name(item) })} onClick={() => move(index, index - 1)}>
                          <ArrowUp className="h-4 w-4" />
                        </Button>
                        <Button variant="ghost" size="icon" className="h-7 w-7" disabled={index === own.length - 1} aria-label={t('nav.customise.down', { name: name(item) })} onClick={() => move(index, index + 1)}>
                          <ArrowDown className="h-4 w-4" />
                        </Button>
                        <Switch
                          checked={!item.hidden}
                          aria-label={t('nav.customise.show', { name: name(item) })}
                          onCheckedChange={(on) => setDraft(draft.map((i) => (i.to === item.to ? { ...i, hidden: !on } : i)))}
                        />
                      </>
                    );
                  }}
                </SortableList>
              </section>
            );
          })}
        </DialogBody>
        <DialogFooter>
          <Button variant="ghost" className="sm:mr-auto" disabled={save.isPending} onClick={() => send({ order: [], hidden: [] })}>
            {t('nav.customise.reset')}
          </Button>
          <Button variant="outline" onClick={onClose}>
            {t('actions.cancel')}
          </Button>
          <Button
            disabled={save.isPending}
            onClick={() => send({ order: draft.map((i) => i.to), hidden: draft.filter((i) => i.hidden).map((i) => i.to) })}
          >
            {t('actions.save')}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
