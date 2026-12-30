# Content site (Angular)

A multi-page Angular 21 site that shows the tenant's published content: a home page with the latest items from every collection, a paginated page per collection (with tag filtering), and a page per item.

Read this before changing anything. It is short on purpose.

## Where things are

| Path | What |
| --- | --- |
| `src/app/app.routes.ts` | Every page and its URL. **Add pages here.** |
| `src/app/pages/` | One component per page. |
| `src/app/app.ts`, `app.html` | Header, navigation, footer: the frame around every page. |
| `src/app/components/` | Reusable pieces: `ItemCard`, `Latest`, `RichText`, `Loading`, `ErrorMessage`. |
| `src/lib/content.ts` | Reads an item's title, image, body, date through its collection's field hints. |
| `src/site.ts` | Site name, tagline, privacy link. |
| `src/main.ts`, `src/app/app.config.ts` | How the app starts and what it provides. |

## How the code is written

- Standalone components with signals: `input()`, `output()`, `computed()`, `resource()`. No NgModules, no zone.js:
  a plain field changed later is not drawn again, a signal is.
- Every component and directive a template uses is in that component's `imports`.
- `@if`, `@for (… ; track …)` and `@switch` in templates, not `*ngIf` and `*ngFor`.
- A template of more than a few lines goes in its own `.html` file beside the class (`templateUrl`).
- A page's route and query parameters arrive as inputs of the same name.
- Templates are type-checked strictly, by the editor and by the published build.

## Common tasks

- **New page**: create `src/app/pages/about-page.ts`, add `{ path: 'about', component: AboutPage }` to
  the children in `src/app/app.routes.ts` **above** the `:instance` routes (the first match wins), and a
  `routerLink` in `app.html` if it belongs in the menu.
- **A dedicated page for one collection**: copy `collection-page.ts` and its template, use the typed
  accessor from API.md, and render its real fields rather than the generic helpers.
- **Links**: `routerLink` for internal pages, never `href`: a full reload drops app state. For the same
  reason a link to an element on the page is `[routerLink]="[]" fragment="id"`.

## Never edit these: DCMS rewrites them

| Path | What |
| --- | --- |
| `src/api/` | The typed client for this tenant's content API, generated from its plugins. |
| `src/dcms/` | Analytics, `<dcms-cookie-consent>` and sign-in helpers (`siteAccessGuard`, `siteUser`). Configure through inputs and options. |
| `openapi.json` | The raw API description. Large: read `src/api/API.md` instead. |

They are regenerated whenever the tenant's plugins change, so an edit there is lost.
Everything else in the project is yours.

## Getting content

1. **Read `src/api/API.md` first.** It lists every collection, form and call, with field names.
   Do not guess field names or response shapes: the most common failure is a page that builds
   and then shows nothing because it read `item.title` instead of `item.data.title`.
2. Use the one client, `api` from `src/lib/api.ts`. Never call `/api/...` by hand.
3. Load with `resource({ params, loader })` and draw all three states: `hasValue()`, `error()` with
   `reload()`, and loading. Read `value()` only after `hasValue()`: it throws after an error.
4. Items look like `{ id, slug, data, publishedAt }`; the fields are under `data`. Media fields
   hold asset ids: `api.media.url(id, 'webp-960')`.
5. `collections` and `forms` (exported from `src/api`) describe what this tenant has, so code
   written against them works for any tenant. For one specific collection, use its typed accessor,
   e.g. `api.news.post.list({ pageSize: 6 })`.

## Pages for signed-in users

When the tenant uses User Authentication, the edge enforces the site's access rules on every
page load, but moving between pages inside this app is not a page load.

- `src/app/app.routes.ts` puts `siteAccessGuard` on the root route: before each page is drawn it asks
  the rules, and sends the visitor to sign in or to the "no access" page. Keep it there.
- To show or hide a link or a section, use `user = siteUser()` or `access = siteAccessFor(() => '/path')`
  as a component's field; both are resources. For a role's permission use the generated client's
  `access.check({ permission })` (see API.md).
- This is the experience, not the protection. Data is protected by the console's
  **Access → API access**; anything written into a component ships to anyone who loads the app.
- A long-open app can outlive its session: on an API error, `signInIfRequired(error)` sends the
  visitor to sign in again and back.

## Styling

- Plain CSS. Change the look in `src/styles/tokens.css` (colours, fonts, spacing) before touching
  rules; `src/styles/base.css` has the shared pieces (`.container`, `.button`, `.field`). A component's
  own rules go in its `styleUrl` file. The preview does not compile SCSS.
- Mobile first: every page must work at 360px wide with no horizontal scroll.
- Keep the focus outline, labelled inputs, heading order and `alt` text.

## The preview and the published site

- The preview compiles components in the browser; the published site is built by `ng build`. A mistake
  in a template may only show in the editor's Problems list or in that build, so check both.
- Keep `outputPath` in `angular.json` as it is: DCMS publishes `dist/`. The build has no network.
- Only a site of files can be published: no server-side rendering.
- Any npm package that runs in a browser may be used. Add, update and remove packages so that
  `package.json` and `package-lock.json` change together: in the editor's Packages view, with the DCMS
  agent's `change_packages`, or with `npm install` on your own machine, committing both files. Keep every
  `@angular/*` package on the same version.
