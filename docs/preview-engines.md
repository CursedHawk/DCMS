# Two preview engines for Angular sites, compared

Measured 2026-12-30/31, before and after Vivari was made faster (31 December), for [ADR 0052](adr/0052-angular-sites.md), on the Angular starter with the sample
workspace's API client. One engine is to be kept and the other removed.

- **Worker** (site kind "Code project"): the esbuild worker React sites use, with Angular's own just-in-time compiler.
- **Vivari** (site kind `NodeApp`, off by default): the project's own `ng serve`, run by Node in the browser.

## Speed

The production build of the console with replayed API answers, a normal browser cache, real npm and
esm.sh, on a 6-core desktop. "Later" is the median of three openings of a draft that has not changed; "edit" is
from the last key typed until the preview shows it, median of four. The worker's includes the 3 s it waits for a
pause in typing, Vivari's 0.3 s (0.5 s before).

| | Worker, first | later | edit | Vivari, first | later | edit | Vivari before: first | later | edit |
|---|---|---|---|---|---|---|---|---|---|
| Chromium | 8.7 s | 7.4 s | 7.3 s | 16 s | 3.3 s | 1.3 s | 81 s | 49 s | 2.4 s |
| Firefox | 24 s | 19 s | 17 s | 31 s | 4.8 s | 2.5 s | 219 s | 130 s | 7.1 s |
| WebKit | 11 s | 11 s | 8 s | 20 s * | 1.4 s * | not measured | 233 s | 238 s | not measured |

\* The runner's page alone, without the console around it, in a container; the console adds some 2 to 3 s in Chromium.

What a later opening of Vivari shows at once is the page as last built. The server is ready behind it 7 to 8 s
after opening (Firefox about 11 s), and **the first edit shows only then**; so does the page itself when the draft
changed elsewhere since. Vite's starters for Vue, Svelte and SolidJS open in 4 to 5 s the first time (28 to 32 s before).

These are not measured on dev yet. Before the change dev was within 3 s of this table (worker 13, 7.5 and 7.7 s;
Vivari 84, 49 and 2.6 s).

| Chromium | Worker | Vivari |
|---|---|---|
| Downloaded the first time | 21 MB | 30 MB |
| Memory, whole browser | about 1.0 GB | about 1.6 GB |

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
| Vue, Svelte, SolidJS (Vite's official starters) | each needs its compiler added to the worker | all three ran unchanged, edits in about 0.1 s |
| Our code | about 300 lines | about 900 lines with tests, plus an address per site, an isolated editor page and a 12 MB static app (2.8 MB compressed) |
| Depends on | esbuild, Angular's compiler, esm.sh | Vivari: first release July 2026, 43 versions since, one main author; and changes of ours to its code (`scripts/patch.mjs`), to be looked at with every upgrade |

## Isolation, on dev

From inside the Vivari preview, framed by a signed-in console: reading and writing admin-api, a request without
reading its answer, the live-update socket, and the preview's own bridge for anything but the site's calls were
all refused. The site's code saw no cookie and could not touch the console's window.

## Not measured

The agent's work in each kind of site, sign-in and forms in the preview, and a real project of ours. The rendered pages were compared by the same browser tests, not pixel by pixel.

## Recommendation

**Keep Vivari for Angular and other frameworks; React sites keep the worker.** The first recommendation was the
opposite, for one reason: 6 seconds against 49 at every opening. That reason is gone. Vivari now opens a site it knows sooner
than the worker and shows an edit in a fifth of the time, with the release's own compiler, and Vue, Svelte
and SolidJS need no code of ours.

What speaks against it: a first opening takes about twice as long, it uses 0.6 GB more memory, pictures from many other
sites are blocked, and it rests on a young project with one main author whose code we now change in a few places. It is pinned, so
nothing changes until we upgrade.

The worker could be made faster as well: it reads and joins all of Angular at every edit, about 2 s of a build, and
waits 3 s for a pause. That has not been tried, and each further framework would still have to be added to it.
