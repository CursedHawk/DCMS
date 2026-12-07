import { useNavigate } from '@tanstack/react-router';
import { Bell, CheckCheck, CircleAlert, CircleCheck, Info, TriangleAlert } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Badge, Button, CenteredSpinner, cn, EmptyState, LoadFailed, Page, PageHeader } from '@dcms/ui';
import {
  type Notification,
  type NotificationSeverity,
  parseParams,
  useMarkAllRead,
  useMarkRead,
  useNotifications,
} from './api';
import { useEnvironments } from '../environments/api';
import { type NotificationPlace, openNotification, placeOf } from './linkPath';
import { relativeTime } from '@dcms/core';

const severityIcon: Record<NotificationSeverity, typeof Info> = {
  Info,
  Success: CircleCheck,
  Warning: TriangleAlert,
  Error: CircleAlert,
};

/** The environment it happened in, drawn as the environment switcher draws it. */
function PlaceBadge({ place }: { place: NotificationPlace | null }) {
  if (!place) return null;
  return (
    <Badge tone="outline" className={cn('shrink-0', place.isProduction ? 'border-destructive/40 text-destructive' : 'border-primary/30 text-primary')}>
      {place.name}
    </Badge>
  );
}

const severityTone: Record<NotificationSeverity, 'secondary' | 'success' | 'warning' | 'destructive'> = {
  Info: 'secondary',
  Success: 'success',
  Warning: 'warning',
  Error: 'destructive',
};

/**
 * The full notification list and detail view — the "clickable for full description" half of
 * the bell. The popover truncates to two lines; this shows the whole thing plus the link to
 * whatever the notification is about.
 */
export function NotificationsPage() {
  const { t } = useTranslation();
  const { data, isLoading, isError, refetch } = useNotifications(true);
  const markAllRead = useMarkAllRead();
  const [selected, setSelected] = useState<Notification | null>(null);

  const items = data?.items ?? [];
  const unread = data?.unreadCount ?? 0;

  return (
    <Page>
      <PageHeader
        title={t('notifications.title')}
        description={t('notifications.pageDescription')}
        actions={
          unread > 0 ? (
            <Button variant="outline" size="sm" onClick={() => markAllRead.mutate()}>
              <CheckCheck className="h-4 w-4" />
              {t('notifications.markAllRead')}
            </Button>
          ) : undefined
        }
      />

      {isLoading ? (
        <CenteredSpinner />
      ) : isError ? (
        <LoadFailed onRetry={() => void refetch()} />
      ) : items.length === 0 ? (
        <EmptyState
          icon={Bell}
          title={t('notifications.empty')}
          description={t('notifications.emptyDescription')}
        />
      ) : (
        <div className="grid grid-cols-1 gap-4 lg:grid-cols-[minmax(0,1fr)_minmax(0,1fr)]">
          <div className="divide-y rounded-lg border bg-card">
            {items.map((n) => (
              <ListRow
                key={n.id}
                notification={n}
                active={selected?.id === n.id}
                onSelect={() => setSelected(n)}
              />
            ))}
          </div>
          <Detail notification={selected} />
        </div>
      )}
    </Page>
  );
}

function ListRow({
  notification,
  active,
  onSelect,
}: {
  notification: Notification;
  active: boolean;
  onSelect: () => void;
}) {
  const { t, i18n } = useTranslation();
  const markRead = useMarkRead();
  const params = parseParams(notification.paramsJson);
  const Icon = severityIcon[notification.severity] ?? Info;
  const place = placeOf(notification, useEnvironments().data);

  return (
    <button
      type="button"
      onClick={() => {
        if (!notification.readAt) markRead.mutate(notification.id);
        onSelect();
      }}
      className={cn(
        'flex w-full items-start gap-3 px-4 py-3 text-left transition-colors hover:bg-muted/50',
        active && 'bg-muted',
        !notification.readAt && 'font-medium',
      )}
    >
      <Icon className="mt-0.5 h-4 w-4 shrink-0 text-muted-foreground" />
      <span className="min-w-0 flex-1">
        <span className="block truncate text-sm">{t(notification.titleKey, params)}</span>
        <span className="mt-0.5 block truncate text-xs font-normal text-muted-foreground">
          {t(notification.bodyKey, params)}
        </span>
      </span>
      <span className="flex shrink-0 flex-col items-end gap-1 text-2xs text-muted-foreground">
        {relativeTime(notification.createdAt, i18n.language)}
        <PlaceBadge place={place} />
      </span>
    </button>
  );
}

function Detail({ notification }: { notification: Notification | null }) {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const environments = useEnvironments().data;

  if (!notification) {
    return (
      <div className="hidden rounded-lg border border-dashed p-8 text-center text-sm text-muted-foreground lg:block">
        {t('notifications.selectPrompt')}
      </div>
    );
  }

  const params = parseParams(notification.paramsJson);
  const place = placeOf(notification, environments);

  return (
    <div className="rounded-lg border bg-card p-5 [overflow-wrap:anywhere]">
      <div className="mb-3 flex items-center gap-2">
        <Badge tone={severityTone[notification.severity]}>{notification.severity}</Badge>
        <PlaceBadge place={place} />
        <span className="text-xs text-muted-foreground">
          {new Date(notification.createdAt).toLocaleString()}
        </span>
      </div>

      <h2 className="text-lg font-semibold">{t(notification.titleKey, params)}</h2>
      <p className="mt-2 whitespace-pre-wrap text-sm text-muted-foreground">
        {t(notification.bodyKey, params)}
      </p>

      {notification.linkPath ? (
        <Button
          className="mt-4"
          size="sm"
          onClick={() => void openNotification(notification, environments, navigate)}
        >
          {place && !place.here ? t('notifications.openIn', { name: place.name }) : t('notifications.view')}
        </Button>
      ) : null}
    </div>
  );
}
