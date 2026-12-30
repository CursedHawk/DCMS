import { expect, it } from 'vitest';
import { plainText, readBuild } from './runnerOutput';

const FAILED = `Changes detected. Rebuilding...
✘ [ERROR] NG9: Property 'nam' does not exist on type '{ name: string; }'. [plugin angular-compiler]

    src/app/app.html:5:36:
      5 │     <a class="brand" routerLink="/">{{ site.nam }}</a>
        ╵                                            ~~~

  Error occurs in the template of component App.

    src/app/app.ts:12:15:
      12 │   templateUrl: './app.html',
         ╵                ~~~~~~~~~~~~

▲ [WARNING] NG8113: RouterLink is not used within the template of App [plugin angular-compiler]

    src/app/app.ts:11:12:
      11 │   imports: [RouterLink],
         ╵             ~~~~~~~~~~

Application bundle generation failed. [0.812 seconds] - 2026-12-30T21:40:00.000Z
`;

it('places what the Angular CLI reports, and forgets it once the next build is clean', () => {
  expect(readBuild(FAILED)).toEqual({
    ok: false,
    problems: [
      { severity: 'error', text: "NG9: Property 'nam' does not exist on type '{ name: string; }'.", file: 'src/app/app.html', line: 5, column: 37, lineText: '    <a class="brand" routerLink="/">{{ site.nam }}</a>' },
      { severity: 'warning', text: 'NG8113: RouterLink is not used within the template of App', file: 'src/app/app.ts', line: 11, column: 13, lineText: '  imports: [RouterLink],' },
    ],
  });
  expect(readBuild(`${FAILED}Changes detected. Rebuilding...\n`)).toBeNull();
  expect(readBuild(`${FAILED}Changes detected. Rebuilding...\nApplication bundle generation complete. [0.2 seconds]\n`)).toEqual({ ok: true, problems: [] });
});

it('reads through colours and a progress line written over itself', () => {
  expect(plainText('\u001b[33m❯\u001b[39m Building...\r\u001b[32m✔\u001b[39m Building...\r\n')).toBe('❯ Building...\n✔ Building...\r\n');
});
