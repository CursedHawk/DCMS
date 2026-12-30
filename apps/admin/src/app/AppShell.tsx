import { Outlet, useRouterState } from '@tanstack/react-router';
import { motion, useReducedMotion } from 'framer-motion';
import { Sparkles } from 'lucide-react';
import { Suspense, useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  AppFrame,
  Button,
  CenteredSpinner,
  ConfirmProvider,
  PermissionProvider,
  PlatformNoticeBand,
  TourOverlay,
  TourProvider,
  useHubRevalidation,
  useSidebarCollapse,
} from '@dcms/ui';
import { AiDock } from '../features/assistant/AiDock';
import { AgentNotifier } from '../features/assistant/AgentNotifier';
import { AiProvider } from '../features/assistant/context';
import { AssistantSessionProvider } from '../features/assistant/session';
import { setAgentPermissions } from '../features/agent/hostStore';
import { LIVE_KEYS } from '../features/notifications/liveMap';
import { NOTIFICATION_HUB, useNotificationHub } from '../features/notifications/useNotificationHub';
import { useMyPermissions, usePlatformNotice } from '../lib/permissions';
import { login, register } from '../auth';
import { useAuth } from '../useAuth';
import { CommandPalette } from './CommandPalette';
import { StorageNotice } from './StorageNotice';
import { Sidebar } from './Sidebar';
import { Topbar } from './Topbar';
import { WorkingContext } from './WorkingContext';
import { useForgetGoneEnvironment } from '../features/environments/api';

export function AppShell() {
  const { t } = useTranslation();
  const { user, loading } = useAuth();
  const me = useMyPermissions(!!user);
  const notice = usePlatformNotice(!!user);
  const [collapsed, toggleCollapse] = useSidebarCollapse();
  const [paletteOpen, setPaletteOpen] = useState(false);
  const [drawerOpen, setDrawerOpen] = useState(false);
  // A site editor opens in focus mode: no app sidebar, no app topbar. Its own header
  // (EditorHeader) has the way back and the job and notification indicators; the sidebar
  // beside the editor's rail and panels made three stacked left columns.
  const focus = useRouterState({ select: (s) => /^\/(sites\/[^/]+(\/node)?|repos\/[^/]+\/code)\/?$/.test(s.location.pathname) });

  // One connection for the whole app, opened here rather than in the bell so that unmounting
  // the popover does not drop the socket. `sub` is the platform user id, which the toast
  // rule compares against a notification's actor to avoid toasting your own actions back.
  useNotificationHub(!!user, user?.profile.sub);
  useForgetGoneEnvironment();

  // Site agents run outside React (ADR 0033) and filter their tools by the same permissions.
  useEffect(() => setAgentPermissions(me.data), [me.data]);

  // What replaced the polling that used to live in the media, chat and deployment
  // queries. The hub carries the news while it is up; this refetches at the three moments it
  // cannot have — when the connection returns, when the tab becomes visible again, and when
  // the browser comes back online — because nothing replays a push that was missed.
  useHubRevalidation({ hub: NOTIFICATION_HUB, keys: LIVE_KEYS, enabled: !!user });

  if (loading) {
    return <CenteredSpinner />;
  }

  if (!user) {
    return <SignIn />;
  }

  return (
    <PermissionProvider value={me.data}>
      <ConfirmProvider>
        <AiProvider>
          <AssistantSessionProvider>
          <TourProvider
            labels={{
              next: t('tour.next'),
              back: t('tour.back'),
              done: t('tour.done'),
              skip: t('tour.skip'),
              start: t('tour.start'),
              dialog: t('tour.dialog'),
              progress: (current, total) => t('tour.progress', { current, total }),
            }}
          >
            {focus ? (
              <main className="relative h-dvh overflow-y-auto">
                <PlatformNoticeBand notice={notice.data} />
                <Suspense fallback={<CenteredSpinner />}>
                  <Outlet />
                </Suspense>
              </main>
            ) : (
              <AppFrame
                navLabel={t('nav.sections')}
                menuLabel={t('nav.openMenu')}
                banner={<PlatformNoticeBand notice={notice.data} />}
                context={<WorkingContext />}
                drawerOpen={drawerOpen}
                onDrawerOpenChange={setDrawerOpen}
                sidebar={({ inDrawer }) => (
                  <Sidebar
                    collapsed={collapsed}
                    onToggle={toggleCollapse}
                    inDrawer={inDrawer}
                    onNavigate={inDrawer ? () => setDrawerOpen(false) : undefined}
                  />
                )}
                topbar={({ menuButton }) => (
                  <Topbar onOpenSearch={() => setPaletteOpen(true)} menuButton={menuButton} />
                )}
              >
                {/*
                 * No page transition.
                 *
                 * There used to be an AnimatePresence fade-and-slide keyed on the pathname, which put
                 * ~180ms of movement between every click and the page arriving — on every navigation,
                 * carrying no information about what had changed. Motion in this app now answers an
                 * action or reports a server-side change; moving the whole page because you clicked a
                 * link does neither.
                 */}
                <Suspense fallback={<CenteredSpinner />}>
                  <Outlet />
                </Suspense>
              </AppFrame>
            )}

            <TourOverlay />
            <CommandPalette open={paletteOpen} onOpenChange={setPaletteOpen} />
            <AiDock />
            <AgentNotifier />
          </TourProvider>
          </AssistantSessionProvider>
        </AiProvider>
      </ConfirmProvider>
      <StorageNotice />
    </PermissionProvider>
  );
}

function SignIn() {
  const { t } = useTranslation();
  const reduced = useReducedMotion();

  return (
    <div className="flex min-h-dvh items-center justify-center bg-gradient-to-br from-background via-background to-accent/30 p-6">
      <motion.div
        initial={reduced ? false : { opacity: 0, y: 12 }}
        animate={{ opacity: 1, y: 0 }}
        className="w-full max-w-sm rounded-xl border bg-card p-8 text-center shadow-xl"
      >
        <div className="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-xl bg-primary text-primary-foreground">
          <Sparkles className="h-6 w-6" aria-hidden />
        </div>
        <h1 className="text-xl font-bold">{t('auth.welcome')}</h1>
        <p className="mt-2 text-sm text-muted-foreground">{t('auth.signInPrompt')}</p>
        <Button className="mt-6 w-full" size="lg" onClick={() => void login()}>
          {t('actions.signIn')}
        </Button>
        <p className="mt-4 text-sm text-muted-foreground">
          {t('auth.noAccount')}{' '}
          <button
            type="button"
            onClick={() => void register()}
            className="font-medium text-primary underline-offset-4 hover:underline"
          >
            {t('actions.signUp')}
          </button>
        </p>
      </motion.div>
    </div>
  );
}
