/**
 * What every React site is type-checked against whatever it installs, without Monaco.
 *
 * <p>`virtual:dcms-palette-types` is produced at build time by vite-plugin-palette-types: real
 * .d.ts for React, plus the names of the platform's own palette. `siteTypes.ts` adds the site's
 * packages to it, for the editor and for an agent's checks alike.</p>
 */

/** Global ambient declarations for the Vite-isms a Mode B site uses. */
export const AMBIENT_EXTRA = `
interface ImportMetaEnv { readonly [key: string]: string | undefined }
interface ImportMeta { readonly env: ImportMetaEnv }
declare module '*.css';
declare module '*.scss';
declare module '*.svg' { const src: string; export default src; }
declare module '*.png' { const src: string; export default src; }
declare module '*.jpg' { const src: string; export default src; }
declare module '*.webp' { const src: string; export default src; }
declare module '*.json' { const value: unknown; export default value; }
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
      // Looser types rather than none: the ambient stub still resolves the Vite-isms.
      console.warn('[ide] palette types unavailable; continuing with reduced type checking', err);
      return { libs: [], ambientModules: [] };
    }
  })();
  return cached;
}
