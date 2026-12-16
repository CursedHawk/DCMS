import { useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { Input, Label } from '@dcms/ui';
import { usePreferredPrefix } from '../features/environments/api';

/**
 * A slug input that can say "this one is taken" in place: the form stays filled, the field is
 * focused, and the message says why and what to do, instead of a toast that is gone in seconds.
 * `taken` is the refused value; the message clears itself as soon as the slug is edited.
 */
export function SlugField({
  id,
  label,
  value,
  onChange,
  taken,
  disabled,
  placeholder,
  prefixed,
}: {
  id: string;
  label?: string;
  value: string;
  onChange: (v: string) => void;
  taken?: string | null;
  disabled?: boolean;
  placeholder?: string;
  /**
   * ADR 0045 S5: a key a solution's publisher prefixes. While a solution with a publisher is
   * preferred here, say so, and offer to put the prefix in front.
   */
  prefixed?: boolean;
}) {
  const { t } = useTranslation();
  const { solution, prefix } = usePreferredPrefix(!!prefixed);
  const bare = !!prefix && !disabled && !value.trim().toLowerCase().startsWith(`${prefix}-`);
  const input = useRef<HTMLInputElement>(null);
  const refused = !!taken && taken === value.trim();

  useEffect(() => {
    if (refused) input.current?.focus();
  }, [refused]);

  return (
    <div className="space-y-1.5">
      <Label htmlFor={id}>{label ?? t('common.slug')}</Label>
      <Input
        ref={input}
        id={id}
        value={value}
        onChange={(e) => onChange(e.target.value)}
        disabled={disabled}
        placeholder={placeholder}
        aria-invalid={refused || undefined}
        aria-describedby={refused ? `${id}-taken` : undefined}
      />
      {bare ? (
        <p className="text-xs text-muted-foreground">
          {t('common.slugPrefix', { prefix, solution: solution?.displayName ?? '' })}{' '}
          <button type="button" className="underline" onClick={() => onChange(`${prefix}-${value.trim()}`)}>
            {t('common.slugAddPrefix', { prefix })}
          </button>
        </p>
      ) : null}
      {refused ? (
        <p id={`${id}-taken`} role="alert" className="text-xs text-destructive [overflow-wrap:anywhere]">
          {t('common.slugTaken', { slug: value.trim() })}
        </p>
      ) : null}
    </div>
  );
}
