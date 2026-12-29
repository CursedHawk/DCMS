/**
 * What every React site is type-checked against whatever it installs, without Monaco.
 *
 * <p>`virtual:dcms-palette-types` is produced at build time by vite-plugin-palette-types: real
 * .d.ts for React, plus the names of the platform's own palette. `siteTypes.ts` adds the site's
 * packages to it, for the editor and for an agent's checks alike.</p>
 */

/** What the site's bundler makes of an import; the files themselves are not all in the editor. */
export const AMBIENT_EXTRA = `
/// <reference path="../vite/client.d.ts" />
`;

export const AMBIENT_PATH = 'file:///node_modules/@dcms-ambient/index.d.ts';

export interface PaletteLib {
  path: string;
  content: string;
}

export interface Palette {
  libs: PaletteLib[];
  /** The palette's packages without declarations here. */
  ambientModules: string[];
}

let cached: Promise<Palette> | null = null;

/** React's declarations and the palette's names, loaded once. */
export function palette(): Promise<Palette> {
  cached ??= (async () => {
    try {
      const { libs, ambientModules } = (await import('virtual:dcms-palette-types')) as Palette;
      return { libs, ambientModules: ambientModules ?? [] };
    } catch (err) {
      // Looser types rather than none.
      console.warn('[ide] palette types unavailable; continuing with reduced type checking', err);
      return { libs: [], ambientModules: [] };
    }
  })();
  return cached;
}
