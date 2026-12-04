import { Info, TriangleAlert, Wrench } from 'lucide-react';
import { cn } from '../cn';

/** The platform's announcement and maintenance mode (ADR 0043), as admin-api and platform-api serve them. */
export interface PlatformNotice {
  message: string | null;
  level: 'info' | 'warning' | 'critical' | string;
  maintenance: boolean;
  maintenanceMessage: string;
}

/**
 * A band across the top of the app: maintenance first, as it is why a save fails, then the
 * announcement. Both texts are the platform operator's own, so nothing here is translated.
 */
export function PlatformNoticeBand({ notice }: { notice: PlatformNotice | null | undefined }) {
  if (!notice) return null;
  const rows = [
    notice.maintenance && { key: 'maintenance', tone: 'warning', Icon: Wrench, text: notice.maintenanceMessage },
    notice.message && {
      key: 'notice',
      tone: notice.level,
      Icon: notice.level === 'info' ? Info : TriangleAlert,
      text: notice.message,
    },
  ].filter(Boolean) as { key: string; tone: string; Icon: typeof Info; text: string }[];

  return (
    <>
      {rows.map(({ key, tone, Icon, text }) => (
        <div
          key={key}
          role={tone === 'info' ? 'status' : 'alert'}
          className={cn(
            'flex items-start gap-2 border-b px-4 py-1.5 text-xs',
            tone === 'critical'
              ? 'border-transparent bg-destructive text-destructive-foreground'
              : tone === 'warning'
                ? 'border-[hsl(var(--warning))]/40 bg-[hsl(var(--warning))]/15 text-foreground'
                : 'border-border bg-secondary text-foreground',
          )}
        >
          <Icon className="mt-px h-3.5 w-3.5 shrink-0" aria-hidden />
          <span className="min-w-0 [overflow-wrap:anywhere]">{text}</span>
        </div>
      ))}
    </>
  );
}
