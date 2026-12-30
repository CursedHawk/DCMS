import type { BuildProblem } from './problems';

/** Colours, and the cursor moves of a progress line. */
// eslint-disable-next-line no-control-regex
const ANSI = /\u001b\[[0-9;?]*[A-Za-z]/g;
export const plainText = (output: string): string => output.replace(ANSI, '').replace(/\r(?!\n)/g, '\n');

/**
 * What a dev server's output says about the last build: the Angular CLI's messages, which are
 * esbuild's (`✘ [ERROR] text … file:line:column:` and the line itself). Null while it is still at it.
 */
export function readBuild(output: string): { ok: boolean; problems: BuildProblem[] } | null {
  // Each build starts by saying so. What came before is about code that has changed since.
  const text = output.slice(Math.max(0, output.lastIndexOf('Building...'), output.lastIndexOf('Changes detected.')));
  const done = /Application bundle generation (complete|failed)|ready in \d/.exec(text);
  if (!done) return null;
  const problems: BuildProblem[] = [];
  for (const m of text.matchAll(/(?:✘|▲) \[(ERROR|WARNING)\] ([\s\S]*?)(?=\n(?:✘|▲) \[|\nApplication bundle|\nWatch mode|$)/g)) {
    const at = /^ {4}(\S.*?):(\d+):(\d+):\n\s*\d+ │ (.*)$/m.exec(m[2]);
    problems.push({
      severity: m[1] === 'ERROR' ? 'error' : 'warning',
      text: m[2].split('\n\n')[0].replace(/ \[plugin [^\]]+\]$/, '').trim(),
      ...(at && !at[1].startsWith('node_modules/') ? { file: at[1], line: Number(at[2]), column: Number(at[3]) + 1, lineText: at[4] } : {}),
    });
  }
  return { ok: done[1] !== 'failed', problems };
}
