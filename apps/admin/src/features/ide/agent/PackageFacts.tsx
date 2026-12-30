import { useQuery } from '@tanstack/react-query';
import { useTranslation } from 'react-i18next';
import { packageInfo } from './packageTools';

/** What npm knows of a package an agent asks to add: what a person weighs before allowing it. */
export function PackageFacts({ packages, name, version }: { packages: string; name: string; version?: string }) {
  const { t, i18n } = useTranslation();
  const info = useQuery({
    queryKey: ['package-info', packages, name, version],
    // A range is npm's to resolve; the latest version says as much about the package.
    queryFn: () => packageInfo(packages, name, version && /^\d+\.\d+\.\d+/.test(version) ? version : undefined),
    staleTime: 10 * 60_000,
    retry: false,
  });
  const p = info.data;
  const known = p?.advisories?.length ?? 0;
  return (
    <p className="px-2.5 pb-1.5 text-2xs text-muted-foreground" data-testid={`package-facts-${name}`}>
      <span className="font-mono">
        {name}
        {p ? `@${p.version}` : ''}
      </span>
      {info.isPending && ' …'}
      {info.isError && ` — ${(info.error as Error).message}`}
      {p &&
        [
          p.weekly != null &&
            t('ide.fn.packages.weekly', { downloads: new Intl.NumberFormat(i18n.language, { notation: 'compact', maximumFractionDigits: 1 }).format(p.weekly) }),
          p.published && t('ide.fn.packages.published', { date: new Date(p.published).toLocaleDateString(i18n.language) }),
          p.license,
        ]
          .filter(Boolean)
          .map((fact) => ` · ${fact}`)}
      {p?.deprecated && <span className="text-destructive"> · {t('ide.fn.packages.deprecated')}</span>}
      {known > 0 && <span className="text-destructive"> · {t('ide.fn.packages.advisories', { count: known })}</span>}
    </p>
  );
}
