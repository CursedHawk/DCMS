import { resource, type ResourceRef } from '@angular/core';
import type { CanActivateChildFn } from '@angular/router';
import type { SiteAccess, SiteUser } from '../api/runtime';
import { askSiteUser, guardSiteRoute, siteAccess } from './access-core';

/**
 * A router guard asking the site's access rules before each page is drawn. Put it on the root route
 * as `canActivateChild: [siteAccessGuard]`, with every page among that route's children.
 */
export const siteAccessGuard: CanActivateChildFn = (_route, state) => guardSiteRoute(state.url.split(/[?#]/)[0] || '/');

/**
 * The signed-in user: null when nobody is, undefined while it is being asked.
 * Call it where a component's fields are set: `readonly user = siteUser();`
 */
export function siteUser(): ResourceRef<SiteUser | null | undefined> {
  return resource({ loader: () => askSiteUser() });
}

/**
 * The site's rules on `path()` for this visitor, to show or hide a link; undefined while asked.
 * Call it where a component's fields are set.
 */
export function siteAccessFor(path: () => string): ResourceRef<SiteAccess | undefined> {
  // A question that could not be asked hides nothing: the server still guards the page's data.
  return resource({ params: path, loader: ({ params }) => siteAccess(params).catch(() => 'allow' as const) });
}
