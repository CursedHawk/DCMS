import { useEffect, useState } from 'react';
import type { SiteAccess, SiteUser } from '../api/runtime';
import { askSiteUser, guardSiteRoute, siteAccess } from './access-core';

/**
 * A react-router loader guarding every navigation. Put it on the root route together with
 * `shouldRevalidate: siteAccessRevalidate`, so it runs before each new page is drawn:
 *
 *   createBrowserRouter([{ element: <Layout />, loader: siteAccessLoader, shouldRevalidate: siteAccessRevalidate, children }])
 */
export async function siteAccessLoader({ request }: { request: Request }): Promise<null> {
  await guardSiteRoute(new URL(request.url).pathname);
  return null;
}

/** Re-runs the root loader whenever the path changes, which react-router does not by itself. */
export function siteAccessRevalidate({
  currentUrl,
  nextUrl,
  defaultShouldRevalidate,
}: {
  currentUrl: URL;
  nextUrl: URL;
  defaultShouldRevalidate: boolean;
}): boolean {
  return currentUrl.pathname !== nextUrl.pathname || defaultShouldRevalidate;
}

/** The signed-in user (null when nobody is), or undefined while it is being asked. */
export function useSiteUser(): SiteUser | null | undefined {
  const [user, setUser] = useState<SiteUser | null | undefined>(undefined);
  useEffect(() => {
    let live = true;
    void askSiteUser().then((u) => live && setUser(u));
    return () => {
      live = false;
    };
  }, []);
  return user;
}

/** The site's rules on `path` for this visitor — to show or hide a link — or undefined while asked. */
export function useSiteAccess(path: string): SiteAccess | undefined {
  const [access, setAccess] = useState<SiteAccess | undefined>(undefined);
  useEffect(() => {
    let live = true;
    setAccess(undefined);
    siteAccess(path)
      .then((a) => live && setAccess(a))
      .catch(() => live && setAccess('allow'));
    return () => {
      live = false;
    };
  }, [path]);
  return access;
}
