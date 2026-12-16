import { Package } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { Link } from '@tanstack/react-router';
import { Badge, usePermissions } from '@dcms/ui';
import { useEnvironments, useSolutionOwners, useSolutions } from '../features/environments/api';
import { solutionPath } from '../features/solutions/model';
import { can, Perm } from '../lib/permissions';

/** Whether this workspace has solutions besides main and the caller may see them. */
export function useOwnersShown() {
  const me = usePermissions();
  const environments = useEnvironments();
  const allowed = can(me, Perm.EnvironmentsManage) || can(me, Perm.EnvironmentsPromote);
  const solutions = useSolutions(allowed && !!environments.data);
  return allowed && (solutions.data?.solutions.length ?? 0) > 1;
}

/**
 * Which solution an item belongs to here (ADR 0046): "In CRM", linking to it, or "In Main". Matched
 * by key, or by row id for kinds whose key is not on the page (sites). Nothing in a workspace with
 * no solutions besides Main.
 */
export function OwnerChip({ kind, itemKey, itemId }: { kind: string; itemKey?: string | null; itemId?: string | null }) {
  const { t } = useTranslation();
  const shown = useOwnersShown();
  const owners = useSolutionOwners(shown);
  const solutions = useSolutions(shown);
  if (!shown || !owners.data || !solutions.data || (!itemKey && !itemId)) return null;
  const row = owners.data.items.find((r) => r.kind === kind && ((itemKey && r.key === itemKey) || (itemId && r.itemId === itemId)));
  const solution = solutions.data.solutions.find((s) => (row ? s.id === row.solutionId : s.isMain));
  if (!solution) return null;
  const name = solution.isMain ? t('lanes.main') : solution.displayName;
  const to: string = solutionPath(solution);
  return (
    <Badge tone="outline" className="shrink-0 gap-1 font-normal">
      <Package className="h-3 w-3" aria-hidden />
      <Link to={to} className="underline-offset-4 hover:underline" title={t('lanes.ownerHint', { name })}>
        {t('lanes.owner', { name })}
      </Link>
    </Badge>
  );
}
