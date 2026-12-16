import { useNavigate } from '@tanstack/react-router';
import {
  ArrowLeft,
  ArrowLeftRight,
  ArrowRight,
  Boxes,
  Compass,
  GitBranch,
  GitCommitHorizontal,
  Info,
  Package,
  PackageOpen,
  Rocket,
  Route,
  Tag,
  type LucideIcon,
} from 'lucide-react';
import { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Button,
  Dialog,
  DialogBody,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  Hint,
  cn,
  useTour,
} from '@dcms/ui';
import { solutionPath } from './model';

/** The guide's chapters, in reading order; each has `title`, `body` and `points` in `solutions.guide.{key}`. */
const STEPS: { key: string; icon: LucideIcon; tab?: string }[] = [
  { key: 'what', icon: Boxes },
  { key: 'main', icon: Package },
  { key: 'pipeline', icon: GitBranch, tab: 'pipeline' },
  { key: 'lanes', icon: Route },
  { key: 'commit', icon: GitCommitHorizontal, tab: 'changes' },
  { key: 'deploy', icon: Rocket, tab: 'deploy' },
  { key: 'versions', icon: Tag, tab: 'versions' },
  { key: 'branches', icon: GitBranch, tab: 'branches' },
  { key: 'move', icon: ArrowLeftRight, tab: 'items' },
  { key: 'share', icon: PackageOpen },
  { key: 'ready', icon: Compass },
];

/**
 * How solutions work, in ten short chapters: the (i) beside the Solutions title says what it is on
 * hover and opens this on click. The last chapter hands over to the page's own tour, which points
 * at the real controls.
 */
export function SolutionsGuide() {
  const { t } = useTranslation();
  const tour = useTour();
  const navigate = useNavigate();
  const [open, setOpen] = useState(false);
  const [index, setIndex] = useState(0);
  // Started once the dialog has closed: the tour's overlay must not sit under the modal.
  const tourNext = useRef(false);
  const nextButton = useRef<HTMLButtonElement>(null);
  const step = STEPS[index];
  const last = index === STEPS.length - 1;
  const points = t(`solutions.guide.${step.key}.points`, { returnObjects: true, defaultValue: [] }) as string[];
  const Icon = step.icon;

  const go = (to: number) => setIndex(Math.max(0, Math.min(STEPS.length - 1, to)));

  return (
    <>
      <Hint label={t('solutions.guide.hover')}>
        <Button
          variant="ghost"
          size="icon"
          className="h-7 w-7 text-muted-foreground"
          aria-label={t('solutions.guide.open')}
          onClick={() => {
            setIndex(0);
            setOpen(true);
          }}
        >
          <Info className="h-4 w-4" aria-hidden />
        </Button>
      </Hint>
      <Dialog open={open} onOpenChange={setOpen}>
        <DialogContent
          className="sm:max-w-xl"
          onKeyDown={(e) => {
            if (e.key === 'ArrowRight') go(index + 1);
            else if (e.key === 'ArrowLeft') go(index - 1);
          }}
          onOpenAutoFocus={(e) => {
            e.preventDefault();
            nextButton.current?.focus();
          }}
          onCloseAutoFocus={(e) => {
            if (!tourNext.current) return;
            tourNext.current = false;
            e.preventDefault();
            tour.start();
          }}
        >
          <DialogHeader>
            <p className="text-xs font-medium uppercase tracking-wide text-muted-foreground">
              {t('solutions.guide.progress', { current: index + 1, total: STEPS.length })}
            </p>
            <DialogTitle className="flex items-center gap-3">
              <span className="flex h-10 w-10 shrink-0 items-center justify-center rounded-full bg-primary/10 text-primary" aria-hidden>
                <Icon className="h-5 w-5" />
              </span>
              {t(`solutions.guide.${step.key}.title`)}
            </DialogTitle>
            <DialogDescription>{t(`solutions.guide.${step.key}.body`)}</DialogDescription>
          </DialogHeader>
          <DialogBody className="space-y-4">
            {step.key === 'pipeline' ? <PipelineSketch /> : null}
            {points.length > 0 ? (
              <ul className="space-y-2 text-sm">
                {points.map((point) => (
                  <li key={point} className="flex gap-2">
                    <span className="mt-1.5 h-1.5 w-1.5 shrink-0 rounded-full bg-primary" aria-hidden />
                    <span>{point}</span>
                  </li>
                ))}
              </ul>
            ) : null}
            {step.tab ? (
              <p className="rounded-md bg-muted px-3 py-2 text-xs text-muted-foreground">
                {t('solutions.guide.where', { tab: t(`solutions.tabs.${step.tab}`) })}
              </p>
            ) : null}
            {last ? (
              <div className="flex flex-wrap gap-2">
                {tour.steps.length > 0 ? (
                  <Button
                    onClick={() => {
                      tourNext.current = true;
                      setOpen(false);
                    }}
                  >
                    <Compass className="h-4 w-4" aria-hidden /> {t('solutions.guide.showMe')}
                  </Button>
                ) : null}
                <Button
                  variant="outline"
                  onClick={() => {
                    setOpen(false);
                    void navigate({ to: solutionPath({ id: '', isMain: true }) });
                  }}
                >
                  {t('solutions.guide.openMain')}
                </Button>
              </div>
            ) : null}
            <nav className="flex justify-center gap-1.5 pt-1" aria-label={t('solutions.guide.chapters')}>
              {STEPS.map((s, i) => (
                <button
                  key={s.key}
                  type="button"
                  className={cn(
                    'h-2 rounded-full transition-all focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring',
                    i === index ? 'w-6 bg-primary' : 'w-2 bg-muted-foreground/30 hover:bg-muted-foreground/60',
                  )}
                  aria-label={t(`solutions.guide.${s.key}.title`)}
                  aria-current={i === index ? 'step' : undefined}
                  onClick={() => go(i)}
                />
              ))}
            </nav>
          </DialogBody>
          <DialogFooter className="flex-row justify-between sm:justify-between">
            <Button variant="ghost" onClick={() => go(index - 1)} disabled={index === 0}>
              <ArrowLeft className="h-4 w-4" aria-hidden /> {t('solutions.guide.back')}
            </Button>
            {last ? (
              <Button onClick={() => setOpen(false)}>{t('solutions.guide.done')}</Button>
            ) : (
              <Button ref={nextButton} onClick={() => go(index + 1)}>
                {t('solutions.guide.next')} <ArrowRight className="h-4 w-4" aria-hidden />
              </Button>
            )}
          </DialogFooter>
        </DialogContent>
      </Dialog>
    </>
  );
}

/** development → staging → production, with two solutions riding it. */
function PipelineSketch() {
  const { t } = useTranslation();
  const stages = ['development', 'staging', 'production'];
  return (
    <div className="rounded-lg border bg-muted/40 p-3" aria-hidden>
      <div className="flex items-center justify-between gap-1 text-xs">
        {stages.map((stage, i) => (
          <div key={stage} className="flex min-w-0 flex-1 items-center gap-1">
            <div className="min-w-0 flex-1 rounded-md border bg-background px-1.5 py-1.5 text-center">
              <div className="truncate font-medium">{stage}</div>
              <div className="mt-1 flex justify-center gap-1">
                <span className="rounded bg-primary/15 px-1 font-mono text-[10px] text-primary">Main</span>
                <span className="rounded bg-emerald-500/15 px-1 font-mono text-[10px] text-emerald-700 dark:text-emerald-300">crm</span>
              </div>
            </div>
            {i < stages.length - 1 ? <ArrowRight className="h-3 w-3 shrink-0 text-muted-foreground" /> : null}
          </div>
        ))}
      </div>
      <p className="mt-2 text-center text-[11px] text-muted-foreground">{t('solutions.guide.pipeline.sketch')}</p>
    </div>
  );
}
