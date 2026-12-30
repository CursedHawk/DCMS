/**
 * What Angular's compiler packages import from Node, for a browser worker (vite-plugin-angular.ts).
 * They read files through the host they are given, so these only have to load.
 */
const absent = (name: string) => (): never => {
  throw new Error(`${name} is not available in the browser.`);
};

/** The packages ask for it while they load, and call what it returns only from Node's own paths. */
export const createRequire = () => absent('require');
export const EOL = '\n';
/** The compiler takes null for "no file of my own". */
export const fileURLToPath = () => null;
export const existsSync = () => false;
export function assert(ok: unknown, message?: string): asserts ok {
  if (!ok) throw new Error(message ?? 'Assertion failed.');
}
export default { existsSync };
