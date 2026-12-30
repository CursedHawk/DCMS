import { describe, expect, it } from 'vitest';
import { angularCompiler } from './angular';
import { resolveRelative, stylesheets } from './vfsPlugin';

const compiler = (files: Record<string, string>) =>
  angularCompiler(files, (importer, spec) => resolveRelative(importer, spec, files), (path) => stylesheets(files, {}).inline(path));

const COMPONENT = `import { Component, input } from '@angular/core';
import { Service } from './service';
import type { Shape } from './shape';

@Component({
  selector: 'app-card',
  templateUrl: './card.html',
  styleUrls: [
    './card.css',
  ],
})
export class Card {
  readonly label = input.required<string>();
  constructor(private readonly service: Service, readonly shape: Shape) {}
}
`;
const FILES = {
  'src/card.ts': COMPONENT,
  'src/card.html': '<b>{{ label() }} "quoted" `ticked`</b>\n',
  'src/card.css': "@import './shared.css';\n.card { color: red; }\n",
  'src/shared.css': '.shared { margin: 0; }\n',
  'src/service.ts': "import { Injectable } from '@angular/core';\n@Injectable({ providedIn: 'root' })\nexport class Service {}\n",
  'src/shape.ts': 'export interface Shape { sides: number }\n',
};

describe('compiling Angular for the preview', () => {
  it('puts the template and styles in the component, and tells the page about its inputs and services', async () => {
    const compiled = (await compiler(FILES)).compile('src/card.ts');
    if (!('js' in compiled)) throw new Error(compiled.errors.map((e) => e.text).join());
    expect(compiled.js).not.toMatch(/templateUrl|styleUrl/);
    expect(compiled.js).toContain(JSON.stringify(FILES['src/card.html']));
    expect(compiled.js).toContain('.shared { margin: 0; }');
    expect(compiled.js).toContain('.card { color: red; }');
    // What `@angular/compiler` reads in the page: a signal input's declaration, and what the constructor takes.
    expect(compiled.js).toMatch(/isSignal: true.*required: true|required: true.*isSignal: true/s);
    expect(compiled.js).toMatch(/ctorParameters = \(\) => \[\s*\{ type: Service \}/);
    expect(compiled.js).toContain("from './service'");
    expect(compiled.js).not.toContain("from './shape'");
  });

  it('keeps styles written beside those it reads', async () => {
    const source = COMPONENT.replace("  selector:", "  styles: '.own { top: 0; }',\n  selector:");
    const compiled = (await compiler({ ...FILES, 'src/card.ts': source })).compile('src/card.ts');
    if (!('js' in compiled)) throw new Error('not compiled');
    expect(compiled.js.match(/\bstyles:/g)).toHaveLength(1);
    expect(compiled.js).toContain('.own { top: 0; }');
  });

  it('says where a file that is not there, a stylesheet it cannot compile, or a slip of syntax is', async () => {
    const at = async (files: Record<string, string>) => {
      const compiled = (await compiler(files)).compile('src/card.ts');
      return 'errors' in compiled ? compiled.errors.map((e) => `${e.location?.line}: ${e.text}`) : [];
    };
    expect(await at({ ...FILES, 'src/card.ts': COMPONENT.replace('./card.html', './crad.html') })).toEqual(['7: Cannot find ./crad.html.']);
    expect(await at({ ...FILES, 'src/card.scss': '', 'src/card.ts': COMPONENT.replace('./card.css', './card.scss') })).toEqual([
      '9: The preview does not compile SCSS: use CSS for src/card.scss.',
    ]);
    // The template and the styles took their own lines and no others: what follows is where it was.
    expect(await at({ ...FILES, 'src/card.ts': COMPONENT.replace('readonly shape: Shape) {}', 'readonly shape: Shape) {') })).toEqual([expect.stringMatching(/^1[67]: '}' expected/)]);
  });
});
