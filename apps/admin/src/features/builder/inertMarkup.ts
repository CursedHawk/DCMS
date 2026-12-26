import DOMPurify from 'dompurify';

/**
 * Author markup (a region, a component template) made safe to paint into the canvas, which lives in the
 * console: whoever opens the builder must not run what another editor wrote. DOMPurify rather than a
 * hand-written denylist, because cleaning a parse and re-parsing the result can disagree (`<noscript>` read
 * with scripting off) and let a handler through. Frames stay, for video embeds, but never `srcdoc`.
 */
export function inertMarkup(html: string): string {
  return DOMPurify.sanitize(html, { ADD_TAGS: ['iframe'], FORBID_ATTR: ['srcdoc'] }); // NOSONAR: frames are for video embeds, see above
}
