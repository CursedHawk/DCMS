import { describe, expect, it } from 'vitest';
import { inertMarkup } from './inertMarkup';

describe('inertMarkup', () => {
  it('drops what would run in the console, including markup that only turns hostile when re-parsed', () => {
    const out = inertMarkup(
      '<img src="x" onerror="steal()"><a href=" java\tscript:steal()">a</a>' +
        '<iframe srcdoc="<script>steal()</script>"></iframe><script>steal()</script>' +
        '<svg><a xlink:href="javascript:steal()"></a></svg>' +
        '<noscript><p title="</noscript><img src=x onerror=steal()>"></p></noscript>' +
        '<noscript><!--</noscript><img src=x onerror=steal()>--></noscript>',
    );
    // Painted the way the canvas paints it, then searched for anything that could run. jsdom does not
    // reproduce a browser's hostile re-parse of `<noscript>`, so those two lines guard, not prove.
    const holder = document.createElement('div');
    holder.innerHTML = out;
    const live = Array.from(holder.querySelectorAll('*')).flatMap((el) =>
      Array.from(el.attributes).filter((a) => a.name.startsWith('on') || a.name === 'srcdoc' || /javascript:/i.test(a.value)),
    );
    expect(live).toEqual([]);
    expect(holder.querySelector('script')).toBeNull();
  });

  it('keeps the layout an editor sees', () => {
    const out = inertMarkup(
      '<header class="top" data-dcms-nav="main" style="color:red"><img src="/m/a.webp" alt="Logo">' +
        '<iframe src="https://www.youtube-nocookie.com/embed/x"></iframe></header>',
    );
    expect(out).toContain('class="top"');
    expect(out).toContain('data-dcms-nav="main"');
    expect(out).toContain('style="color:red"');
    expect(out).toContain('<img src="/m/a.webp" alt="Logo">');
    expect(out).toContain('src="https://www.youtube-nocookie.com/embed/x"');
  });
});
