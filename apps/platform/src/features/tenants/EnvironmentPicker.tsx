import { useState } from 'react';
import { Check, ChevronsUpDown, Layers } from 'lucide-react';
import { Button, cn, Popover, PopoverContent, PopoverTrigger } from '@dcms/ui';
import type { TenantEnvironment } from './api';

/**
 * Which of the tenant's environments (ADR 0028) the page's per-environment parts show: its
 * domains, apps and member roles. "Workspace environment", because this console's own
 * environment (EnvironmentBand) is another thing. Production in the destructive tone, as in the
 * tenant admin; one still being copied cannot be picked, as there is nothing to show yet.
 */
export function EnvironmentPicker({
  environments,
  selected,
  onSelect,
}: {
  environments: TenantEnvironment[];
  selected: TenantEnvironment;
  onSelect: (environment: TenantEnvironment) => void;
}) {
  const [open, setOpen] = useState(false);
  const tone = selected.isProduction
    ? 'border-destructive/40 bg-destructive/10 text-destructive-text hover:bg-destructive/15'
    : 'border-primary/30 bg-primary/10 text-primary hover:bg-primary/15';

  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverTrigger asChild>
        <Button
          variant="outline"
          size="sm"
          className={cn('min-w-0 shrink gap-1.5', tone)}
          aria-label={`Workspace environment: ${selected.name}. Change`}
        >
          <Layers className="h-3.5 w-3.5 shrink-0" aria-hidden />
          <span className="truncate">{selected.name}</span>
          <ChevronsUpDown className="h-3.5 w-3.5 shrink-0 opacity-60" aria-hidden />
        </Button>
      </PopoverTrigger>
      <PopoverContent align="start" className="w-64 p-1.5">
        <p className="px-2 py-1 text-xs font-medium text-muted-foreground">Workspace environment</p>
        {environments.map((env) => (
          <button
            key={env.id}
            type="button"
            disabled={!env.ready}
            onClick={() => {
              setOpen(false);
              if (env.id !== selected.id) onSelect(env);
            }}
            className="flex w-full items-center justify-between gap-2 rounded-sm px-2 py-1.5 text-sm hover:bg-accent disabled:cursor-not-allowed disabled:opacity-60"
          >
            <span className="flex min-w-0 items-center gap-2">
              <span aria-hidden className={cn('h-2 w-2 shrink-0 rounded-full', env.isProduction ? 'bg-destructive' : 'bg-primary')} />
              <span className="truncate">{env.name}</span>
            </span>
            {env.id === selected.id && <Check className="h-4 w-4 shrink-0 text-primary" aria-hidden />}
            {!env.ready && <span className="shrink-0 text-xs text-muted-foreground">Setting up</span>}
          </button>
        ))}
        {environments.length === 1 && (
          <p className="px-2 pb-1 pt-2 text-xs text-muted-foreground">This workspace has production only.</p>
        )}
      </PopoverContent>
    </Popover>
  );
}
