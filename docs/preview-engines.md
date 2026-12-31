# Two preview engines for Angular sites, compared

Measured 2026-12-30/31 for [ADR 0052](adr/0052-angular-sites.md), on the Angular starter with the sample
workspace's API client. One engine is to be kept and the other removed.

- **Worker** (site kind "Code project"): the esbuild worker React sites use, with Angular's own just-in-time compiler.
- **Vivari** (site kind `NodeApp`, off by default): the project's own `ng serve`, run by Node in the browser.

## Speed

The production build of the console with replayed API answers, a normal browser cache, real npm and
esm.sh, on a 6-core desktop. "Later" is the median of three openings; "edit" is from the last key typed until
the preview shows it, median of four. The worker's includes the 3 s it waits for a pause in typing, Vivari's 0.5 s. WebKit ran in a
container; its edit is one of two, and Vivari there kept no packages between openings.

| | Worker, first | Worker, later | Worker, edit | Vivari, first | Vivari, later | Vivari, edit |
|---|---|---|---|---|---|---|
| Chromium | 9.6 s | 6.3 s | 7.3 s | 81 s | 49 s | 2.4 s |
| Firefox | 24 s | 19 s | 17 s | 219 s | 130 s | 7.1 s |
| WebKit | 11 s | 11 s | 8 s | 233 s | 238 s | not measured |

Signed in on dev, in Chromium, with the test1 workspace's real content (sites `angular-check` and `node-check`):
worker 13 s first, 7.5 s later, 7.7 s per edit; Vivari 84 s, 49 s and 2.6 s. No console errors in either.

| Chromium | Worker | Vivari |
|---|---|---|
| Downloaded the first time | 21 MB | 43 MB |
| Memory, whole browser | about 1.0 GB | about 1.7 GB |

## Mistakes

Ten mistakes, each made alone. "Release" is what `ng build` does with it in the sandbox. The editor's own
checks (Angular's language service) are the same in both kinds of site.

| Mistake | Release | Editor | Worker preview | Vivari preview |
|---|---|---|---|---|
| Wrong type in a class | refused | reported | shows the page | reported |
| Syntax error in a class | refused | reported | reported | reported |
| Unknown property in a template | refused | reported | shows the page, the value empty | reported |
| Wrong type for an input | refused | reported | shows the page | reported |
| Required input left out | refused | reported | part of the page, error in the console | reported |
| Component not in `imports` | refused | reported | part of the page, error in the console | reported |
| Import of a missing file | refused | reported | reported | reported |
| Package not installed | refused | reported | reported | reported |
| Unclosed block in a template | refused | reported | empty page, error in the console | reported |
| Exception at run time | builds | – | empty page, error in the console | empty page, error in the console |

The editor reports all nine that a release refuses, with the same codes. Vivari's preview does too, since
it runs the same compiler.

## Everything else

| | Worker | Vivari |
|---|---|---|
| The same compiler as the release | no: just in time, in the page | yes |
| Component SCSS | reported as not supported | by the project's own tools (not tried) |
| Pictures from other sites | shown | blocked unless that site sends `Cross-Origin-Resource-Policy` (many do not) |
| Storage in the preview (consent banner, sign-in kept) | none, lent by the console | its own |
| A site without `package-lock.json` | works | cannot be previewed |
| Vue, Svelte, SolidJS (Vite's official starters) | each needs its compiler added to the worker | all three ran unchanged: 28 to 32 s the first time, edits in about 0.1 s |
| Our code | about 300 lines | about 700 lines, plus an address per site, an isolated editor page and a 12 MB static app |
| Depends on | esbuild, Angular's compiler, esm.sh | Vivari: first release July 2026, 43 versions since, one main author; patches esbuild for Angular |

## Isolation, on dev

From inside the Vivari preview, framed by a signed-in console: reading and writing admin-api, a request without
reading its answer, the live-update socket, and the preview's own bridge for anything but the site's calls were
all refused. The site's code saw no cookie and could not touch the console's window.

## Not measured

The agent's work in each kind of site, sign-in and forms in the preview, and a real project of ours. The rendered pages were compared by the same browser tests, not pixel by pixel.

## Recommendation

**Keep the worker, remove Vivari.** An editor is opened many times a day, and 6 seconds against 49 decides how it
feels; in Firefox and WebKit Vivari takes minutes. What the worker's preview does not see, the editor already reports, with
the release's own codes.

Its weak point is the time after an edit, and that can be improved: today every build reads and joins all
of Angular again, about 2 s of a build measured alone, while compiling the site's own code takes 0.07 s.
Bundling the packages once and only the site's code per edit is the next step, and React sites gain from it too.

Keep Vivari instead if running any framework unchanged matters more than opening quickly: Vue, Svelte and
SolidJS worked in it without any code of ours, and their edits show at once.
