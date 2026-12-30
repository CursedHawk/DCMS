import type { TFunction } from 'i18next';
import { useTranslation } from 'react-i18next';
import { CenteredSpinner, Popover, PopoverContent, PopoverTrigger, Progress } from '@dcms/ui';
import { useActivities, useActivity, type Activity } from './activity';

const fraction = ({ done, total }: Activity) => (done !== undefined && total ? done / total : null);

/** "45 / 124", a percentage of one thing, or how many so far where the whole is unknown. */
function amount({ done, total }: Activity, t: TFunction): string {
  if (done === undefined) return '';
  if (total === undefined) return t('ide.activity.files', { count: done });
  return total === 1 ? `${Math.round(done * 100)} %` : `${Math.floor(done)} / ${total}`;
}

/** What the editor is loading, as desktop IDEs show it: one step with its bar, all of them on a click. */
export function ActivityBar() {
  const { t } = useTranslation();
  const running = useActivities((s) => s.running);
  // One that knows how far it is says the most.
  const main = running.find((a) => fraction(a) !== null) ?? running.at(-1);
  if (!main) return null;
  const label = t(`ide.activity.${main.kind}`);

  return (
    <Popover>
      <PopoverTrigger asChild>
        <button type="button" data-testid="activity" className="flex min-w-0 items-center gap-2 hover:text-foreground" title={t('ide.activity.show')}>
          <span className="truncate">{label}</span>
          <span className="shrink-0 tabular-nums">{amount(main, t)}</span>
          <Progress value={fraction(main)} label={label} className="w-28 shrink-0" />
          {running.length > 1 && <span className="shrink-0 tabular-nums">+{running.length - 1}</span>}
        </button>
      </PopoverTrigger>
      <PopoverContent side="top" align="end" className="w-80 space-y-3 p-3 text-xs" aria-label={t('ide.activity.title')}>
        {running.map((a) => (
          <div key={a.id} className="space-y-1">
            <div className="flex gap-2">
              <span className="flex-1">{t(`ide.activity.${a.kind}`)}</span>
              <span className="tabular-nums text-muted-foreground">{amount(a, t)}</span>
            </div>
            <Progress value={fraction(a)} label={t(`ide.activity.${a.kind}`)} />
            {a.item && <div className="truncate text-muted-foreground">{a.item}</div>}
          </div>
        ))}
      </PopoverContent>
    </Popover>
  );
}

/** An editor on its way: its code, its site, its files. The bar sits where the editor's own will. */
export function EditorLoading() {
  const { t } = useTranslation();
  // At once: one of these follows another while an editor opens, and the bar should not blink between them.
  useActivity('editor', true, 0);
  return (
    <div className="flex h-dvh flex-col">
      <div className="flex flex-1 flex-col justify-center">
        <CenteredSpinner label={t('common.loading')} />
      </div>
      <div className="flex h-6 shrink-0 items-center justify-end border-t bg-card px-3 text-2xs text-muted-foreground">
        <ActivityBar />
      </div>
    </div>
  );
}
