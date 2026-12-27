import { ArrowRight } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { arrayMove, toastApiError, useConfirm } from '@dcms/ui';
import { previewStages, useOrderStages, type Environment } from './api';

/**
 * Moves a stage within its lane, once the new route is confirmed (ADR 0049): each stage then takes
 * deployments from the one now before it, which is what moving it is for and not to be a surprise.
 */
export function useMoveStage() {
  const { t } = useTranslation();
  const confirm = useConfirm();
  const order = useOrderStages();
  const onError = (e: unknown) => toastApiError(e, t);
  return async (lane: string, stages: Environment[], from: number, to: number) => {
    const ids = arrayMove(stages, from, to).map((s) => s.id);
    try {
      const { stages: routes, live } = await previewStages(lane, ids);
      const takes = (names: string[]) => (names.length > 0 ? names.join(', ') : t('lanes.move.nothing'));
      const changed = routes.filter((r) => takes(r.before) !== takes(r.after));
      const ok = await confirm({
        title: t('lanes.move.title', { name: stages[from]!.name }),
        // Spans: the description is a paragraph.
        description: (
          <span className="flex flex-col gap-3">
            <span>{routes.map((r) => r.name).join(' → ')}</span>
            {changed.length > 0 ? (
              <span className="flex flex-col gap-1">
                <span className="font-medium text-foreground">{t('lanes.move.routes')}</span>
                {changed.map((r) => (
                  <span key={r.id} className="flex flex-wrap items-center gap-1.5">
                    <span className="font-medium text-foreground">{r.name}:</span>
                    <span className="line-through">{takes(r.before)}</span>
                    <ArrowRight className="h-3.5 w-3.5" role="img" aria-label={t('lanes.move.becomes')} />
                    <span className="text-foreground">{takes(r.after)}</span>
                  </span>
                ))}
              </span>
            ) : null}
            {live ? <span className="font-medium text-foreground">{t('lanes.move.live', live)}</span> : null}
          </span>
        ),
        confirmLabel: t('lanes.move.confirm'),
      });
      if (ok) order.mutate({ lane, ids }, { onError });
    } catch (e) {
      onError(e);
    }
  };
}
