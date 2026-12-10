import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Button,
  Input,
  Label,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  toastApiError,
} from '@dcms/ui';
import { type Solution, usePublisherMutations, usePublishers } from './api';

/* ADR 0045 S5: publishers -- who makes a solution, and the prefix what it adds starts with. */

const NONE = '-';

/** ADR 0045 S5: the publisher of a solution, whose prefix what it adds from then on starts with. */
export function PublisherPicker({ solution }: { solution: Solution }) {
  const { t } = useTranslation();
  const publishers = usePublishers();
  const m = usePublisherMutations();
  return (
    <div className="flex flex-wrap items-center gap-2 text-sm">
      <span className="text-muted-foreground">{t('deployments.publishers.publisher')}</span>
      <Select
        value={solution.publisherId ?? NONE}
        onValueChange={(v) =>
          m.assign.mutate({ solution: solution.id, publisherId: v === NONE ? null : v }, { onError: (err) => toastApiError(err, t) })
        }
      >
        <SelectTrigger className="w-56" aria-label={t('deployments.publishers.publisher')}>
          <SelectValue />
        </SelectTrigger>
        <SelectContent>
          <SelectItem value={NONE}>{t('deployments.publishers.none')}</SelectItem>
          {(publishers.data ?? []).map((p) => (
            <SelectItem key={p.id} value={p.id}>
              {p.displayName} ({p.prefix}-)
            </SelectItem>
          ))}
        </SelectContent>
      </Select>
    </div>
  );
}

export function CreatePublisher() {
  const { t } = useTranslation();
  const m = usePublisherMutations();
  const [name, setName] = useState('');
  const [prefix, setPrefix] = useState('');
  return (
    <form
      className="flex flex-col gap-2 sm:flex-row sm:items-end"
      onSubmit={(e) => {
        e.preventDefault();
        m.create.mutate(
          { uniqueName: name.trim(), prefix: prefix.trim() },
          { onSuccess: () => (setName(''), setPrefix('')), onError: (err) => toastApiError(err, t) },
        );
      }}
    >
      <div className="flex flex-1 flex-col gap-1">
        <Label htmlFor="publisher-name">{t('deployments.publishers.name')}</Label>
        <Input id="publisher-name" value={name} maxLength={63} placeholder="contoso" onChange={(e) => setName(e.target.value.toLowerCase())} />
      </div>
      <div className="flex flex-col gap-1">
        <Label htmlFor="publisher-prefix">{t('deployments.publishers.prefix')}</Label>
        <Input id="publisher-prefix" className="sm:w-32" value={prefix} maxLength={8} placeholder="cts"
          onChange={(e) => setPrefix(e.target.value.toLowerCase())} />
      </div>
      <Button type="submit" variant="outline" disabled={!name.trim() || !/^[a-z][a-z0-9]{1,7}$/.test(prefix.trim()) || m.create.isPending}>
        {t('deployments.publishers.create')}
      </Button>
    </form>
  );
}
