# ADR 0052: Angular sites, and which preview engine

**Status:** accepted (2026-12-30); the preview engine is still to be chosen · kanban epic #809 · extends [0051](0051-site-packages.md)

## Context

Code sites were React only. The release build never was: it runs the project's own `npm run build` in
the sandbox and publishes `dist/`. What tied a site to React was around it: the starter, the generated
files, the in-browser preview, the type checker and the agent's instructions.

## Decision

Decided by the user on 2026-12-30:

- Only sites that build to static files. No Node servers for tenants, so image builders such as Railpack
  are not used.
- Angular first; Vue, Svelte and Solid after it.
- Previews run in the browser. The server builds releases only.
- Two preview engines are built, compared, and one is kept: the existing esbuild worker extended with
  Angular, and Vivari (Node in the browser) as a site mode of its own.
- Angular's language service works in the editor from the first release.

### The framework is read from package.json

A site is Angular when its `package.json` depends on `@angular/core` (`site-source/framework.ts`). There
is no framework column and no new render mode for it: an Angular site is a `ReactApp` ("Code project")
site, and what is stored cannot disagree with the repository.

### One starter, one generated layer per framework

- `packages/site-template-angular` is an Angular CLI project with signals and no zone.js. It shares its API
  client instance, content helpers and styles with the React content template.
- `src/api/` is the same for both. `src/dcms/` differs: `analytics.ts` and `access-core.ts` are shared, and
  each framework has its own consent banner and access helpers. `generated-files` and `api-fingerprint` take
  `?framework=`; the editor asks with what package.json says.
- `angular.json` writes straight into `dist/` and does not inline fonts, which would need the network. For a
  project that keeps the CLI's default, the builder takes `dist/<project>/browser` when there is only one.

### Angular in the esbuild worker

- Components are compiled in the page by `@angular/compiler` (just in time), after the transform the
  Angular CLI itself uses for unit tests (`@angular/compiler-cli/private/tooling`). It writes down what the
  compiler would otherwise know from types: signal inputs and constructor parameters. `templateUrl` and
  `styleUrl(s)` are replaced by the files' text on the same line, so positions stay true.
- The app gets an address kept in memory, joined to the preview's address bar as React Router's is.
- Not covered: component SCSS (reported as an error), and template type errors, which the language service
  reports instead.

### The language service

- `@angular/language-service` runs in the editor's TypeScript worker, as a plugin of TypeScript's own project
  service over in-memory files, which is how Angular's own tests host it. It is loaded only for an
  Angular site, and answers for `.html` templates and for `.ts` files.
- An agent's `check_types` uses it as well, and after a change to any class it checks every template.
- `vite-plugin-angular.ts` adapts the packages, which are made for Node. The service is for one major version
  (21); a site on another gets TypeScript's own checks only.
- Angular 21, not 22: 22 needs TypeScript 6, and the editor has 5.9.

### Vivari, as a site mode of its own (`NodeApp`)

- `NodeApp` is a code project like `ReactApp`: the same repository, build, packages, agent and editor. Only
  the preview differs, so a site can become the other by changing its mode. It is offered only where the
  platform console switches it on ("Site kinds offered").
- **The runner has an origin of its own, one per site:** `run-{site id}.{managed zone}`. Vivari runs the
  packages' code in workers of the page that hosts it; on the console's origin that code could call
  admin-api as whoever is signed in. site-host serves the page (`SiteRunner.cs`) from files in the console's
  image (`apps/site-runner`), and its policy lets only the console frame it and only npm be fetched from.
- **The editor is a page of its own too:** `/sites/{id}/node`. Shared memory between workers needs a
  cross-origin isolated document, so nginx sends COOP and COEP for that path alone, and going in or out is a
  page load. Isolation cuts a popup off from its opener, so the preview's sign-in also reports on a
  `BroadcastChannel`.
- The site's API calls go through the runner to the same `previewBridge` and `previewProxyTarget` as before.
- The runner changes its own copy of the project: esbuild and Rollup as WebAssembly, `baseHref`, and Angular's
  build cache switched on. A site without a `package-lock.json` cannot be previewed this way.

#### What makes it fast (2026-12-31)

As published, Vivari took 81 s to a first preview and 44 s to a later one. Every file operation in it is a
blocking call to another thread (about 0.1 ms), and it made some 330,000 of them. What the runner does instead:

- **It installs the packages itself** (`install.ts`): downloads what the lockfile names, checks the hashes and hands
  Vivari one archive, which it also keeps for the next opening. Packages only Angular's command line uses,
  more than half, are left out, and `serve.ts` starts the dev server in its place.
- **Processes know what is in `node_modules`** (`scripts/patch.mjs`), from a list the installer writes, and ask the
  file system only for what is in files. This is a change to Vivari's own code, made when the runner is built; the
  build fails when an upgrade of the pinned version words that code differently.
- **What was made of the packages is kept**: Angular's bundles of them, and the large modules as rewritten for
  Vivari's loader. Both go when the lockfile changes.
- **The page as last built is kept** (`kept.ts`). When the draft is still exactly what it was built from, the
  next opening shows it at once, with live data, while the server starts behind it; the first change
  brings in the server's page.

## Consequences

- TypeScript and Angular's service are each published as one file that every editor worker imports
  (`sharedByWorkers` in `vite-plugin-angular.ts`). Inside each worker's own bundle they made the console's
  build outgrow the CI runners' memory; as files of their own a browser also downloads them once.
- Moving to a new Angular major means changing the starter, its lockfile and the console's `@angular/*`
  packages together.
- React sites get `src/dcms/access-core.ts` at their next automatic refresh; `access.ts` exports what it did.

## Vivari, as measured before building on it (2026-12-30)

The starter's `ng serve` ran in a cross-origin isolated frame in Chromium, Firefox and WebKit. First
preview: about 47 s, 142 s and 171 s; an edit appeared after 3 to 9 s.
