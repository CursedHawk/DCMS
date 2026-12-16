import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Badge,
  Button,
  Callout,
  Checkbox,
  Dialog,
  DialogBody,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  Input,
  Label,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  Switch,
  toastApiError,
} from '@dcms/ui';
import { ChoiceList } from './ChoiceList';
import { useAddEnvironment, useCopyScopes, type Environment, type Environments } from './api';
import { lanesOf } from './lanes';

export const ENVIRONMENT_NAME = /^[a-z0-9](?:[a-z0-9-]{0,30}[a-z0-9])?$/;

export type Purpose = 'stage' | 'feature' | 'service';
const EMPTY = 'empty';

/**
 * A new environment in three steps, each one decision: what it is for (a stage of a lane, a
 * temporary branch, or the first stage of a new service lane -- ADR 0046) and where it goes, its
 * name and what it starts as, and what data comes with it. The configuration of the one it copies
 * always comes; data is ticked.
 */
export function NewEnvironmentDialog({
  data,
  onClose,
  onCreated,
  initial,
}: {
  data: Environments;
  onClose: () => void;
  onCreated: (env: Environment) => void;
  /** Opened from a lane or a station: what is already decided. */
  initial?: { purpose?: Purpose; lane?: string; from?: string };
}) {
  const all = data.environments;
  const lanes = lanesOf(data);
  const { t } = useTranslation();
  const add = useAddEnvironment();
  const scopes = useCopyScopes();
  // Only what is ready can be copied: one still being set up has nothing complete to give.
  const usable = all.filter((e) => e.ready !== false);
  const production = usable.find((e) => e.isProduction);
  // The main lane's front stage (development, most often).
  const firstStage = lanes[0]?.stages.find((e) => e.ready !== false);
  const branchable = usable.filter((e) => e.purpose !== 'service');

  const [step, setStep] = useState<1 | 2 | 3>(initial?.purpose ? 2 : 1);
  const [purpose, setPurpose] = useState<Purpose | null>(initial?.purpose ?? null);
  const [name, setName] = useState('');
  const [from, setFrom] = useState<string>(initial?.from ?? production?.id ?? '');
  const [lane, setLane] = useState<string>(initial?.lane ?? data.workspaceId);
  const [position, setPosition] = useState(0);
  const laneView = lanes.find((l) => l.lane.id === lane) ?? lanes[0];
  // Production stays the main lane's last stage; a service lane may get a new live stage after its last.
  const positions = laneView ? laneView.stages.length + (laneView.lane.isMain ? 0 : 1) : 1;
  const [deleteWhenMerged, setDeleteWhenMerged] = useState(true);
  const [copy, setCopy] = useState<string[]>([]);

  const empty = from === EMPTY;
  const source = all.find((e) => e.id === from);
  const nameTaken = all.some((e) => e.name === name.trim());
  const nameOk = ENVIRONMENT_NAME.test(name.trim()) && !nameTaken;
  const personal = copy.some((c) => scopes.data?.find((x) => x.scope === c)?.personalData);

  const create = () =>
    add.mutate(
      {
        name: name.trim(),
        ...(empty ? { empty: true } : { from, copy: copy.length > 0 ? copy : undefined }),
        ...(purpose === 'feature' ? { feature: true, deleteWhenMerged } : {}),
        ...(purpose === 'service' ? { service: true } : {}),
        ...(purpose === 'stage' ? { lane, position } : {}),
      },
      { onSuccess: (env) => onCreated(env as Environment), onError: (err) => toastApiError(err, t) },
    );

  const where =
    purpose === 'stage'
      ? ''
      : purpose === 'feature'
        ? t('environments.new.whereFeature', { name: source?.name ?? '' })
        : t('environments.new.whereService');

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent wide>
        <DialogHeader>
          <DialogTitle>{t('environments.new.title')}</DialogTitle>
          <DialogDescription>{t('environments.new.step', { step, count: purpose === 'feature' || !empty ? 3 : 2 })}</DialogDescription>
        </DialogHeader>
        <DialogBody className="space-y-4">
          {step === 1 ? (
            <ChoiceList<Purpose>
              label={t('environments.new.purpose')}
              value={purpose}
              onChange={(p) => {
                setPurpose(p);
                // A feature most often branches the first stage (development); a copy starts from production.
                setFrom(p === 'feature' ? (firstStage?.id ?? production?.id ?? '') : (production?.id ?? ''));
              }}
              choices={[
                { value: 'stage', title: t('environments.purposes.stage'), description: t('environments.new.stageHint') },
                { value: 'feature', title: t('environments.purposes.feature'), description: t('environments.new.featureHint') },
                { value: 'service', title: t('environments.purposes.service'), description: t('environments.new.serviceHint') },
              ]}
            />
          ) : null}

          {step === 2 ? (
            <>
              <div className="space-y-1.5">
                <Label htmlFor="new-env-name">{t('environments.name')}</Label>
                <Input
                  id="new-env-name"
                  value={name}
                  placeholder={purpose === 'feature' ? `${source?.name ?? 'development'}-feature1` : purpose === 'service' ? 'billing' : 'staging'}
                  onChange={(e) => setName(e.target.value.toLowerCase())}
                />
                <p className="text-xs text-muted-foreground">
                  {nameTaken ? t('environments.new.nameTaken') : t('environments.new.nameHint')}
                </p>
              </div>
              {purpose === 'stage' && laneView ? (
                <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                  {lanes.length > 1 ? (
                    <div className="space-y-1.5">
                      <Label htmlFor="new-env-lane">{t('lanes.new.lane')}</Label>
                      <Select value={lane} onValueChange={(v) => (setLane(v), setPosition(0))}>
                        <SelectTrigger id="new-env-lane">
                          <SelectValue />
                        </SelectTrigger>
                        <SelectContent>
                          {lanes.map((l) => (
                            <SelectItem key={l.lane.id} value={l.lane.id}>
                              {t('lanes.lane', { name: l.lane.name })}
                            </SelectItem>
                          ))}
                        </SelectContent>
                      </Select>
                    </div>
                  ) : null}
                  <div className="space-y-1.5">
                    <Label htmlFor="new-env-position">{t('lanes.new.position')}</Label>
                    <Select value={String(position)} onValueChange={(v) => setPosition(Number(v))}>
                      <SelectTrigger id="new-env-position">
                        <SelectValue />
                      </SelectTrigger>
                      <SelectContent>
                        {Array.from({ length: positions }, (_, i) => (
                          <SelectItem key={i} value={String(i)}>
                            {i < laneView.stages.length
                              ? t('lanes.new.before', { name: laneView.stages[i].name })
                              : laneView.stages.length > 0
                                ? t('lanes.new.afterLive', { name: laneView.stages[laneView.stages.length - 1].name })
                                : t('lanes.new.first')}
                          </SelectItem>
                        ))}
                      </SelectContent>
                    </Select>
                  </div>
                </div>
              ) : null}
              <div className="space-y-1.5">
                <Label>{purpose === 'feature' ? t('environments.new.branchOf') : t('environments.new.startFrom')}</Label>
                <ChoiceList<string>
                  label={purpose === 'feature' ? t('environments.new.branchOf') : t('environments.new.startFrom')}
                  value={from}
                  onChange={setFrom}
                  columns={2}
                  choices={[
                    ...(purpose === 'feature' ? branchable : usable).map((e) => ({
                      value: e.id,
                      title: purpose === 'feature' ? e.name : t('environments.new.copyOf', { name: e.name }),
                      description: t(`environments.purposes.${e.isProduction ? 'production' : e.purpose}`),
                    })),
                    ...(purpose === 'feature'
                      ? []
                      : [{ value: EMPTY, title: t('environments.new.empty'), description: t('environments.new.emptyHint') }]),
                  ]}
                />
              </div>
              {purpose === 'feature' ? (
                <label className="flex items-start gap-3 rounded-lg border p-3">
                  <Switch checked={deleteWhenMerged} onCheckedChange={setDeleteWhenMerged} className="mt-0.5" />
                  <span className="text-sm">
                    <span className="block font-medium">{t('environments.deleteWhenMerged')}</span>
                    <span className="block text-xs text-muted-foreground">{t('environments.new.deleteWhenMergedHint')}</span>
                  </span>
                </label>
              ) : null}
            </>
          ) : null}

          {step === 3 ? (
            <>
              <p className="text-sm">{t('environments.new.configurationComes', { name: source?.name ?? '' })}</p>
              {scopes.data && scopes.data.length > 0 ? (
                <fieldset className="space-y-2">
                  <legend className="mb-2 text-sm font-medium">{t('environments.copyData')}</legend>
                  {scopes.data.map(({ scope, personalData }) => (
                    <label key={scope} className="flex items-center gap-2 text-sm">
                      <Checkbox
                        checked={copy.includes(scope)}
                        onCheckedChange={(on) => setCopy((prev) => (on === true ? [...prev, scope] : prev.filter((x) => x !== scope)))}
                      />
                      <span className="min-w-0">{t(`environments.copyScopes.${scope}`, { defaultValue: scope })}</span>
                      {personalData ? <Badge tone="warning">{t('environments.personalData')}</Badge> : null}
                    </label>
                  ))}
                </fieldset>
              ) : null}
              {personal ? <Callout tone="warning">{t('environments.personalDataHint')}</Callout> : null}
            </>
          ) : null}

          {step > 1 && where ? <p className="text-xs text-muted-foreground">{where}</p> : null}
        </DialogBody>
        <DialogFooter>
          {step > 1 ? (
            <Button variant="outline" onClick={() => setStep((s) => (s === 3 ? 2 : 1))}>
              {t('actions.back')}
            </Button>
          ) : (
            <Button variant="outline" onClick={onClose}>
              {t('actions.cancel')}
            </Button>
          )}
          {step === 1 ? (
            <Button disabled={!purpose} onClick={() => setStep(2)}>
              {t('actions.next')}
            </Button>
          ) : step === 2 && !empty ? (
            <Button disabled={!nameOk || !from} onClick={() => setStep(3)}>
              {t('actions.next')}
            </Button>
          ) : (
            <Button disabled={!nameOk || add.isPending} onClick={create}>
              {t('environments.new.create', { name: name.trim() || '…' })}
            </Button>
          )}
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
