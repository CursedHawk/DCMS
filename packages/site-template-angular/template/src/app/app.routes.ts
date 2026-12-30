import type { Routes } from '@angular/router';
import { siteAccessGuard } from '../dcms';
import { CollectionPage } from './pages/collection-page';
import { HomePage } from './pages/home-page';
import { ItemPage } from './pages/item-page';
import { NotFoundPage } from './pages/not-found-page';

/**
 * Every page of the site, in one place. Add a page by creating it in `src/app/pages/` and adding a
 * route here, above the `:instance` patterns: the first match wins.
 *
 * The guard asks the site's access rules (User Authentication) before each page is drawn: moving
 * between pages inside the app never reaches them otherwise. Without rules it lets everything through.
 */
export const routes: Routes = [
  {
    path: '',
    canActivateChild: [siteAccessGuard],
    children: [
      { path: '', pathMatch: 'full', component: HomePage },
      { path: ':instance/:contentType', component: CollectionPage },
      { path: ':instance/:contentType/:slug', component: ItemPage },
      { path: '**', component: NotFoundPage },
    ],
  },
];
