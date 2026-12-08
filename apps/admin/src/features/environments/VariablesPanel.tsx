import { KeyRound, Plus, Trash2, Unlink } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Badge,
  Button,
  Card,
  CardContent,
  CenteredSpinner,
  Checkbox,
  Input,
  LoadFailed,
  SectionHeader,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  toastApiError,
} from '@dcms/ui';
import { textPaths, useConfigItems, useVariableMutations, useVariables, type EnvironmentVariable } from './api';

const SECRETS = '$secrets/';
// Kinds that keep a secret in their own store (IEnvironmentConfigKind.ApplySecretAsync).
const SECRET_KINDS = ['plugins', 'api-connections'];

/**
 * An environment's variables and secrets, and which settings come from them (ADR 0044): the
 * configuration names `${{ vars.NAME }}`, deploys as that, and each environment resolves it with
 * its own value here.
 */
export function VariablesPanel({ environmentId }: { environmentId: string }) {
  const { t } = useTranslation();
  const variables = useVariables(environmentId);
  const { set, remove, unbind } = useVariableMutations(environmentId);
  const [name, setName] = useState('');
  const [value, setValue] = useState('');
  const [secret, setSecret] = useState(false);

  if (variables.isLoading) return <CenteredSpinner />;
  if (variables.isError) return <LoadFailed onRetry={() => void variables.refetch()} />;
  const { variables: list = [], uses = [] } = variables.data ?? {};
  const busy = set.isPending || remove.isPending || unbind.isPending;
  const usedBy = (v: EnvironmentVariable) =>
    uses.filter((u) => u.expression.includes(`${v.secret ? 'secrets' : 'vars'}.${v.name}`)).length;

  return (
    <div className="flex flex-col gap-6">
      <section className="flex flex-col gap-3">
        <SectionHeader title={t('environments.variables.title')} description={t('environments.variables.hint')} />
        {list.length > 0 ? (
          <Card>
            <CardContent className="divide-y p-0">
              {list.map((v) => (
                <div key={v.name} className="flex flex-wrap items-center gap-2 p-3 text-sm">
                  {v.secret ? <KeyRound className="h-4 w-4 text-muted-foreground" aria-label={t('environments.variables.secret')} /> : null}
                  <span className="font-mono text-xs">{v.name}</span>
                  <span className="min-w-0 flex-1 truncate text-muted-foreground">
                    {v.secret ? t('environments.variables.hidden') : v.value}
                  </span>
                  <Badge tone="outline">{t('environments.variables.uses', { count: usedBy(v) })}</Badge>
                  <Button
                    variant="ghost"
                    size="icon"
                    disabled={busy || usedBy(v) > 0}
                    aria-label={t('environments.variables.remove', { name: v.name })}
                    onClick={() => remove.mutate(v.name, { onError: (e) => toastApiError(e, t) })}
                  >
                    <Trash2 className="h-4 w-4" />
                  </Button>
                </div>
              ))}
            </CardContent>
          </Card>
        ) : (
          <p className="text-sm text-muted-foreground">{t('environments.variables.none')}</p>
        )}
        <form
          className="flex flex-col gap-2 sm:flex-row sm:items-center"
          onSubmit={(e) => {
            e.preventDefault();
            set.mutate(
              { name: name.trim(), value, secret },
              {
                onSuccess: () => {
                  setName('');
                  setValue('');
                },
                onError: (err) => toastApiError(err, t),
              },
            );
          }}
        >
          <Input
            className="font-mono sm:w-48"
            aria-label={t('environments.variables.name')}
            placeholder="API_HOST"
            value={name}
            onChange={(e) => setName(e.target.value)}
          />
          <Input
            type={secret ? 'password' : 'text'}
            autoComplete="off"
            aria-label={t('environments.variables.value')}
            placeholder={t('environments.variables.value')}
            value={value}
            onChange={(e) => setValue(e.target.value)}
          />
          <label className="flex shrink-0 items-center gap-2 text-sm">
            <Checkbox checked={secret} onCheckedChange={(c) => setSecret(c === true)} />
            {t('environments.variables.secret')}
          </label>
          <Button type="submit" variant="outline" disabled={!name.trim() || busy}>
            <Plus className="h-4 w-4" /> {t('environments.variables.set')}
          </Button>
        </form>
      </section>

      <section className="flex flex-col gap-3">
        <SectionHeader title={t('environments.variables.usesTitle')} description={t('environments.variables.usesHint')} />
        {uses.length > 0 ? (
          <Card>
            <CardContent className="divide-y p-0">
              {uses.map((u) => (
                <div key={`${u.kind}/${u.key}${u.path}`} className="flex flex-wrap items-center gap-2 p-3 text-sm">
                  <Badge tone="outline">{t(`deployments.kinds.${u.kind}`, { defaultValue: u.kind })}</Badge>
                  <span className="font-mono text-xs [overflow-wrap:anywhere]">
                    {u.key} {u.path}
                  </span>
                  <span className="min-w-0 flex-1 font-mono text-xs text-muted-foreground [overflow-wrap:anywhere]">{u.expression}</span>
                  <Button
                    variant="ghost"
                    size="icon"
                    disabled={busy}
                    aria-label={t('environments.variables.unbind', { setting: `${u.key} ${u.path}` })}
                    onClick={() => unbind.mutate(u, { onError: (e) => toastApiError(e, t) })}
                  >
                    <Unlink className="h-4 w-4" />
                  </Button>
                </div>
              ))}
            </CardContent>
          </Card>
        ) : null}
        <BindForm environmentId={environmentId} variables={list} />
      </section>
    </div>
  );
}

/** Makes one text setting of an item, or a secret it keeps, come from a variable. */
function BindForm({ environmentId, variables }: { environmentId: string; variables: EnvironmentVariable[] }) {
  const { t } = useTranslation();
  const [open, setOpen] = useState(false);
  const items = useConfigItems(environmentId, open);
  const { bind } = useVariableMutations(environmentId);
  const [item, setItem] = useState('');
  const [path, setPath] = useState('');
  const [secretName, setSecretName] = useState('');
  const [expression, setExpression] = useState('');

  if (!open) {
    return (
      <Button variant="outline" className="self-start" onClick={() => setOpen(true)}>
        <Plus className="h-4 w-4" /> {t('environments.variables.bind')}
      </Button>
    );
  }
  if (items.isLoading) return <CenteredSpinner />;
  if (items.isError) return <LoadFailed onRetry={() => void items.refetch()} />;
  const all = items.data ?? [];
  const chosen = all.find((i) => `${i.kind}/${i.key}` === item);
  const secrets = variables.filter((v) => v.secret);
  const paths = chosen ? [...textPaths(chosen.value), ...(SECRET_KINDS.includes(chosen.kind) ? [SECRETS] : [])] : [];
  const isSecret = path === SECRETS;
  // An API connection keeps one secret, `key`; a plugin's are named by the plugin.
  const fixedSecret = chosen?.kind === 'api-connections' ? 'key' : null;
  const target = isSecret ? SECRETS + (fixedSecret ?? secretName.trim()) : path;

  return (
    <form
      className="flex flex-col gap-2"
      onSubmit={(e) => {
        e.preventDefault();
        if (!chosen) return;
        bind.mutate(
          { kind: chosen.kind, key: chosen.key, path: target, expression },
          {
            onSuccess: () => {
              setPath('');
              setExpression('');
            },
            onError: (err) => toastApiError(err, t),
          },
        );
      }}
    >
      <div className="flex flex-col gap-2 sm:flex-row">
        <Select value={item} onValueChange={(v) => (setItem(v), setPath(''))}>
          <SelectTrigger className="sm:w-64" aria-label={t('environments.variables.item')}>
            <SelectValue placeholder={t('environments.variables.item')} />
          </SelectTrigger>
          <SelectContent>
            {all.map((i) => (
              <SelectItem key={`${i.kind}/${i.key}`} value={`${i.kind}/${i.key}`}>
                {t(`deployments.kinds.${i.kind}`, { defaultValue: i.kind })}: {i.label}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
        <Select value={path} onValueChange={(p) => (setPath(p), setExpression(''))} disabled={!chosen}>
          <SelectTrigger className="sm:w-64" aria-label={t('environments.variables.setting')}>
            <SelectValue placeholder={t('environments.variables.setting')} />
          </SelectTrigger>
          <SelectContent>
            {paths.map((p) => (
              <SelectItem key={p} value={p}>
                <span className="font-mono text-xs">{p === SECRETS ? t('environments.variables.aSecret') : p}</span>
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
        {isSecret && !fixedSecret ? (
          <Input
            className="font-mono sm:w-48"
            aria-label={t('environments.variables.secretName')}
            placeholder={t('environments.variables.secretName')}
            value={secretName}
            onChange={(e) => setSecretName(e.target.value)}
          />
        ) : null}
      </div>
      <div className="flex flex-col gap-2 sm:flex-row">
        {isSecret ? (
          <Select value={expression} onValueChange={setExpression}>
            <SelectTrigger className="sm:w-64" aria-label={t('environments.variables.expression')}>
              <SelectValue placeholder={t('environments.variables.pickSecret')} />
            </SelectTrigger>
            <SelectContent>
              {secrets.map((v) => (
                <SelectItem key={v.name} value={`\${{ secrets.${v.name} }}`}>
                  {v.name}
                </SelectItem>
              ))}
            </SelectContent>
          </Select>
        ) : (
          <Input
            className="font-mono"
            aria-label={t('environments.variables.expression')}
            placeholder="https://${{ vars.API_HOST }}/v1"
            value={expression}
            onChange={(e) => setExpression(e.target.value)}
          />
        )}
        <Button type="submit" disabled={!chosen || !path || target === SECRETS || !expression.trim() || bind.isPending}>
          {t('environments.variables.bindSubmit')}
        </Button>
      </div>
    </form>
  );
}
