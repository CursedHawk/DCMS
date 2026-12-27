import { ArrowDown, ArrowUp } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { SortableList, useRowIds } from '@dcms/ui';

/** One of a site's menus: its links in order, moved by the handle or the arrows (ADR 0049). */
export function MenuOrder({
  title,
  items,
  onMove,
}: {
  title: string;
  items: { label: string; to: string }[];
  onMove: (from: number, to: number) => void;
}) {
  const { t } = useTranslation();
  // Two links may share a name and an address.
  const rows = useRowIds(items.length);
  const move = (from: number, to: number) => {
    rows.move(from, to);
    onMove(from, to);
  };
  const arrow = 'shrink-0 rounded p-1 text-muted-foreground hover:text-foreground disabled:opacity-30';
  return (
    <section className="space-y-1">
      <h4 className="px-2 text-xs font-medium text-muted-foreground">{title}</h4>
      <SortableList
        items={items}
        getId={(_, i) => rows.ids[i]!}
        getLabel={(item) => item.label}
        onMove={move}
        aria-label={title}
        itemClassName="flex items-center gap-1 rounded-md px-1 py-1 text-sm hover:bg-accent/50"
      >
        {(item, handle, i) => (
          <>
            {handle}
            <span className="min-w-0 flex-1 truncate">{item.label}</span>
            <span className="max-w-[40%] shrink-0 truncate text-xs text-muted-foreground">{item.to}</span>
            <button type="button" aria-label={t('siteMenus.up', { name: item.label })} disabled={i === 0} onClick={() => move(i, i - 1)} className={arrow}>
              <ArrowUp className="h-3.5 w-3.5" aria-hidden />
            </button>
            <button type="button" aria-label={t('siteMenus.down', { name: item.label })} disabled={i === items.length - 1} onClick={() => move(i, i + 1)} className={arrow}>
              <ArrowDown className="h-3.5 w-3.5" aria-hidden />
            </button>
          </>
        )}
      </SortableList>
    </section>
  );
}
