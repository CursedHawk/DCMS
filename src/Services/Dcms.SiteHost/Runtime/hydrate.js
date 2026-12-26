/*
 * Mode A client hydration runtime (dependency-free).
 *
 * The prerenderer emits data-bound / plugin components as inert placeholders:
 *   <div data-dcms-component="BlogList"
 *        data-dcms-props='{"heading":"Latest posts"}'
 *        data-dcms-bindings='[{"propPath":"items","instanceSlug":"blog",
 *                              "query":{"contentType":"post","pageSize":10}}]'></div>
 *
 * On load we walk those placeholders, fetch each binding's published content from
 * the tenant delivery API (/api/{slug}/{contentType}), and render the result in
 * place. The delivery API is reached through the site-host proxy on the same
 * origin, so no auth header or absolute base URL is needed.
 *
 * `props` may carry presentation choices made in the builder:
 *   layout      cards | tiles | list | compact | feature | article | video |
 *               audio | downloads
 *   arrangement grid | masonry | carousel   (cards and tiles only)
 *   columns     1..4, or absent to fit as many as fit
 *   cardVariant outline | raised | soft | plain
 *   titleField / bodyField / imageField / linkField / metaField / tagsField
 *               which field fills each slot, instead of guessing from key names;
 *               "-" means leave the slot empty
 *   excerptLength, heading, subheading, moreLabel, moreHref, linkLabel, emptyText
 *
 * The builder draws the same layouts in its canvas
 * (packages/gjs-blocks/src/preview.ts). The two are separate implementations —
 * this one ships to every published site and must stay dependency-free ES5 —
 * so a change to either belongs in both.
 *
 * **Styling belongs to the site, not to this file.** Every class emitted here is
 * styled by the block stylesheet in the site's own styles/global.css, from theme
 * tokens, so plugin content follows the site's design kit and the author can
 * restyle it. What this file injects is a `:where()` fallback at zero
 * specificity, for pages whose stylesheet predates those rules — the site's own
 * CSS always wins, whatever order the sheets load in.
 */
(function () {
  'use strict';

  var GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
  // Fallback content type per data-bound component (mirrors the site-components
  // registry) for bindings saved before the query carried contentType.
  var CONTENT_TYPE = {
    BlogList: 'post',
    ArticleView: 'article',
    GalleryGrid: 'gallery',
    CarouselView: 'slide',
    VideoPlayer: 'video',
    AudioPlayer: 'track',
    DownloadList: 'file',
    SearchBox: 'result',
  };
  var TITLE_KEYS = ['title', 'name', 'heading', 'headline', 'label', 'artist'];
  var BODY_KEYS = ['excerpt', 'summary', 'description', 'body', 'content', 'text', 'caption'];
  var IMAGE_KEYS = ['coverImage', 'heroImage', 'image', 'images', 'cover', 'thumbnail', 'thumb', 'photo', 'poster', 'src'];
  var MEDIA_KEYS = ['source', 'asset', 'url', 'src', 'file', 'audio', 'video', 'track', 'media', 'href'];
  var LINK_KEYS = ['linkUrl', 'href', 'url', 'link'];
  var META_KEYS = ['publishedAt', 'date', 'publishedOn', 'category', 'author', 'kind'];
  var TAG_KEYS = ['tags', 'categories', 'keywords', 'labels'];
  // Field mapping meaning "leave this slot empty" — empty already means "guess".
  var FIELD_NONE = '-';

  function esc(s) {
    return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
    });
  }

  // A link that would run as script instead of leading somewhere: writing content is not writing code.
  // The URL parser skips control characters and spaces, so they are skipped here too.
  function safeUrl(url) {
    return /^(javascript|vbscript):/i.test(String(url).replace(/[^!-\uffff]+/g, '')) ? '' : url;
  }

  // Item HTML, rebuilt from the elements and attributes rich text may have, less `id`: an item must not
  // pose as one of the page's own #dcms-* data blocks (the list of the server's
  // HtmlContentSanitizer, which cleans rich text but not Markdown or a tenant's own long texts).
  // Rebuilt node by node from an inert document, never patched up as text. Mirrors cleanInto() in render.ts.
  var SAFE_TAGS = /^(P|BR|HR|SPAN|DIV|H[1-6]|STRONG|B|EM|I|U|S|STRIKE|DEL|INS|MARK|SUB|SUP|SMALL|BLOCKQUOTE|PRE|CODE|UL|OL|LI|A|IMG|FIGURE|FIGCAPTION|TABLE|THEAD|TBODY|TFOOT|TR|TH|TD|CAPTION|COLGROUP|COL)$/;
  var SAFE_ATTRS = /^(href|title|target|rel|src|alt|width|height|colspan|rowspan|class|dir|start|type|reversed)$/;
  function cleanInto(target, html) {
    function copy(from, to) {
      for (var n = from.firstChild; n; n = n.nextSibling) {
        if (n.nodeType === 3) to.appendChild(document.createTextNode(n.data));
        if (n.nodeType !== 1 || !SAFE_TAGS.test(n.tagName)) continue;
        var el = document.createElement(n.tagName);
        for (var i = 0; i < n.attributes.length; i++) {
          var a = n.attributes[i];
          if (SAFE_ATTRS.test(a.name)) el.setAttribute(a.name, a.name === 'href' || a.name === 'src' ? safeUrl(a.value) : a.value);
        }
        copy(n, el);
        to.appendChild(el);
      }
    }
    target.textContent = '';
    copy(new DOMParser().parseFromString(html, 'text/html').body, target);
  }

  // Rich text and rendered Markdown start with a block element; anything else is plain text, `<` and all.
  // Mirrors isMarkup() and plainText() in preview.ts.
  function isMarkup(value) {
    return /^\s*<(p|h[1-6]|ul|ol|blockquote|pre|table|figure|div|img|hr)[\s>/]/i.test(value);
  }

  // The words of it, for a slot that shows text: a card's excerpt, an attribute.
  function plainText(value) {
    if (!isMarkup(value)) return value;
    return value
      .replace(/<br\b[^<>]*>|<\/(p|h[1-6]|li|blockquote|pre|tr|td|th|figcaption|div)>/gi, ' ')
      .replace(/<[^<>]*>/g, '')
      .replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&nbsp;/g, ' ').replace(/&amp;/g, '&')
      .replace(/\s+/g, ' ').trim();
  }

  function parseJSON(value, fallback) {
    if (!value) return fallback;
    try {
      return JSON.parse(value);
    } catch (e) {
      return fallback;
    }
  }

  // Resolve a media reference to a URL. Accepts a bare asset GUID (→ delivery
  // endpoint), an existing URL, an array (→ first element), or an object holding
  // a media key / id / url.
  function mediaUrl(ref) {
    if (!ref) return '';
    if (Array.isArray(ref)) return ref.length ? mediaUrl(ref[0]) : '';
    if (typeof ref === 'object') ref = pick(ref, MEDIA_KEYS) || ref.id || ref.assetId || '';
    ref = String(ref);
    return GUID.test(ref) ? '/api/media/' + ref + '/original' : safeUrl(ref);
  }

  // A library track plays from its AAC copy, not the original: a WAV is ten times the bytes
  // for the same listening. The delivery API serves the original until the copy exists.
  // Mirrors playable() in preview.ts.
  var LIBRARY_ORIGINAL = /^(\/api\/media\/[0-9a-f-]{36})\/original$/i;
  function playable(url) {
    return url.replace(LIBRARY_ORIGINAL, '$1/aac');
  }

  // A YouTube link plays in YouTube's own player, not a <video> tag that cannot load it. The
  // privacy-enhanced host sets no cookies until the visitor presses play. Mirrors
  // youtubeEmbed() in preview.ts and videoTarget() in site-runtime's mediaComponents.tsx.
  var YOUTUBE = /(?:youtube(?:-nocookie)?\.com\/(?:watch\?(?:.*&)?v=|embed\/|shorts\/|live\/)|youtu\.be\/)([\w-]{11})/;
  function youtubeEmbed(url) {
    var m = YOUTUBE.exec(url || '');
    return m ? 'https://www.youtube-nocookie.com/embed/' + m[1] + '?rel=0' : null;
  }

  // Read a field by path, following dots — mirrors readField() in preview.ts.
  //
  // Tenant-defined fields do not sit beside the plugin's own: a content type
  // that declares custom fields nests them under one key (`values.barva`),
  // because the plugin cannot know their names in advance. A flat lookup found
  // exactly the fields every tenant shares and none of the ones that make a site
  // specific. The trailing search is the other half: an unqualified `barva` also
  // finds `values.barva`, so the field name the author sees in the plugin's own
  // admin screen is the one that works here.
  function readField(data, path) {
    if (!data || typeof data !== 'object' || !path) return undefined;
    if (path.indexOf('.') !== -1) {
      var parts = path.split('.');
      var current = data;
      for (var i = 0; i < parts.length; i++) {
        if (current == null || typeof current !== 'object') return undefined;
        current = current[parts[i]];
      }
      return current;
    }

    var direct = data[path];
    if (direct != null && direct !== '') return direct;

    for (var key in data) {
      if (!Object.prototype.hasOwnProperty.call(data, key)) continue;
      var bag = data[key];
      if (bag && typeof bag === 'object' && !Array.isArray(bag)) {
        var nested = bag[path];
        if (nested != null && nested !== '') return nested;
      }
    }
    return direct;
  }

  function pick(data, keys) {
    if (!data || typeof data !== 'object') return undefined;
    for (var i = 0; i < keys.length; i++) {
      var v = readField(data, keys[i]);
      if (v != null && v !== '') return v;
    }
    return undefined;
  }

  // A slot's value: the author's explicit field mapping when they made one,
  // otherwise the first conventionally-named field that holds something. The
  // mapping exists because the guess is only as good as the tenant's naming.
  function slot(data, explicit, keys) {
    if (explicit === FIELD_NONE) return undefined;
    if (explicit) {
      var v = readField(data, explicit);
      return v === '' ? undefined : v;
    }
    return pick(data, keys);
  }

  // A date rendered the way a reader expects. Anything that is not a date is
  // passed through, because the meta slot is as often a category as a timestamp.
  function formatMeta(value) {
    if (value == null) return '';
    var text = String(value);
    if (!/^\d{4}-\d{2}-\d{2}/.test(text)) return text;
    var date = new Date(text);
    if (Number.isNaN(date.getTime())) return text;
    try {
      return date.toLocaleDateString(undefined, { year: 'numeric', month: 'long', day: 'numeric' });
    } catch (e) {
      return text;
    }
  }

  function truncate(text, max) {
    if (!max || text.length <= max) return text;
    var cut = text.slice(0, max);
    var space = cut.lastIndexOf(' ');
    return (space > max * 0.6 ? cut.slice(0, space) : cut).replace(/[\s,;:.–—-]+$/, '') + '…';
  }

  function tagsOf(value) {
    if (value == null) return [];
    var list = Array.isArray(value) ? value : String(value).split(/\s*[,;]\s*/);
    var out = [];
    for (var i = 0; i < list.length && out.length < 6; i++) {
      var tag = String(list[i]).trim();
      if (tag) out.push(tag);
    }
    return out;
  }

  // Expand an item-link pattern: `{slug}`, `{id}` and `{anyField}` are
  // substituted, and a pattern with no placeholder at all is the folder a detail
  // page lives in — `/events/` means `/events/{slug}`. A placeholder that
  // resolves to nothing yields no link rather than an address with a hole in it.
  // Mirrors expandLink() in preview.ts.
  function expandLink(pattern, item, d) {
    if (!pattern) return '';
    var value = function (key) {
      if (key === 'slug') return String((item && item.slug) || '');
      if (key === 'id') return String((item && item.id) || '');
      var found = readField(d, key);
      return found == null ? '' : String(found);
    };
    if (pattern.indexOf('{') === -1) {
      var slug = value('slug');
      if (!slug) return '';
      return pattern.replace(/\/+$/, '') + '/' + encodeURIComponent(slug);
    }
    var missing = false;
    var url = pattern.replace(/\{([^}]*)\}/g, function (_, key) {
      var resolved = value(String(key).trim());
      if (!resolved) missing = true;
      return encodeURIComponent(resolved);
    });
    return missing ? '' : url;
  }

  // Where one item links to. Three sources, most explicit first: a field the
  // author mapped, a pattern they typed, then the conventional guess. FIELD_NONE
  // on the mapping is the only way to say a card must not be clickable, so it
  // outranks all of them. Mirrors linkFor() in preview.ts.
  function linkFor(item, d, props) {
    if (props.linkField === FIELD_NONE) return '';
    if (props.linkField) {
      var explicit = readField(d, props.linkField);
      if (explicit != null && explicit !== '') return String(explicit);
    }
    if (props.itemLink) {
      var built = expandLink(String(props.itemLink), item, d);
      if (built) return built;
    }
    var guess = pick(d, LINK_KEYS);
    return guess == null ? '' : String(guess);
  }

  // Every slot of one item, resolved once. Mirrors slotsOf() in preview.ts.
  function slotsOf(item, props) {
    var d = (item && item.data) || item || {};
    var body = slot(d, props.bodyField, BODY_KEYS);
    var meta = slot(d, props.metaField, META_KEYS);
    var title = slot(d, props.titleField, TITLE_KEYS);
    var link = safeUrl(linkFor(item, d, props));
    body = body == null ? '' : String(body);
    return {
      title: title == null ? '' : String(title),
      body: truncate(plainText(body), Number(props.excerptLength || 0) || 0),
      html: isMarkup(body) ? body : '',
      image: mediaUrl(slot(d, props.imageField, IMAGE_KEYS)),
      link: link,
      media: mediaUrl(slot(d, undefined, MEDIA_KEYS)),
      meta: meta == null ? '' : formatMeta(meta),
      tags: tagsOf(slot(d, props.tagsField, TAG_KEYS)),
    };
  }

  function tagsHtml(tags) {
    if (!tags.length) return '';
    return '<div class="dcms-tags">' + tags.map(function (t) {
      return '<span class="dcms-tag">' + esc(t) + '</span>';
    }).join('') + '</div>';
  }

  /*
   * A fallback sheet, at zero specificity.
   *
   * The real styling for all of these classes lives in the site's own
   * styles/global.css, generated from its design kit — that is what makes plugin
   * content look like the rest of the site instead of like a widget. This exists
   * only for a page whose stylesheet predates those rules, so that a block still
   * renders as something rather than as a stack of unstyled text.
   *
   * Every selector is wrapped in `:where()`, which contributes no specificity at
   * all, so a single site rule beats all of it regardless of source order. The
   * custom properties are the ones the theme actually emits (`--dcms-*`); the
   * literals after the comma are only reached when no theme is loaded.
   */
  function injectStylesOnce() {
    if (document.getElementById('dcms-hydrate-styles')) return;
    var muted = 'var(--dcms-color-muted,#6b7280)';
    var border = 'var(--dcms-color-border,#e5e7eb)';
    var radius = 'var(--dcms-radius,.5rem)';
    var gap = 'var(--dcms-space-md,1rem)';
    var style = document.createElement('style');
    style.id = 'dcms-hydrate-styles';
    style.textContent = [
      ':where(.dcms-collection){display:grid;gap:' + gap + ';grid-template-columns:repeat(auto-fill,minmax(16rem,1fr));width:100%;}',
      ':where(.dcms-collection[data-columns="1"]){grid-template-columns:minmax(0,1fr);}',
      ':where(.dcms-collection[data-columns="2"]){grid-template-columns:repeat(2,minmax(0,1fr));}',
      ':where(.dcms-collection[data-columns="3"]){grid-template-columns:repeat(3,minmax(0,1fr));}',
      ':where(.dcms-collection[data-columns="4"]){grid-template-columns:repeat(4,minmax(0,1fr));}',
      ':where(.dcms-collection[data-layout="masonry"]){display:block;columns:3;column-gap:' + gap + ';}',
      ':where(.dcms-collection[data-layout="masonry"]>*){break-inside:avoid;margin-bottom:' + gap + ';}',
      ':where(.dcms-collection[data-layout="carousel"]){grid-auto-flow:column;grid-auto-columns:minmax(16rem,1fr);overflow-x:auto;scroll-snap-type:x mandatory;}',
      ':where(.dcms-collection-head){display:flex;flex-wrap:wrap;align-items:baseline;justify-content:space-between;gap:.5rem;margin-bottom:' + gap + ';}',
      ':where(.dcms-heading){margin:0;font-family:var(--dcms-font-heading,inherit);font-size:1.5rem;}',
      ':where(.dcms-more){font-weight:600;text-decoration:none;white-space:nowrap;}',
      ':where(.dcms-card){display:flex;flex-direction:column;overflow:hidden;border:1px solid ' + border + ';border-radius:' + radius + ';background:var(--dcms-color-surface,#fff);}',
      ':where(.dcms-card-img){width:100%;aspect-ratio:16/9;object-fit:cover;display:block;}',
      ':where(.dcms-card-body){padding:' + gap + ';display:flex;flex-direction:column;gap:.5rem;}',
      ':where(.dcms-card-title){margin:0;font-family:var(--dcms-font-heading,inherit);font-size:1.1rem;}',
      ':where(.dcms-card-text){margin:0;color:' + muted + ';font-size:.95rem;line-height:1.5;}',
      ':where(.dcms-card-meta){margin:0;color:' + muted + ';font-size:.8rem;text-transform:uppercase;letter-spacing:.06em;}',
      ':where(a.dcms-card-link){text-decoration:none;color:inherit;display:block;}',
      ':where(.dcms-tile){position:relative;display:block;overflow:hidden;border-radius:' + radius + ';}',
      ':where(.dcms-tile img){width:100%;height:100%;object-fit:cover;display:block;}',
      ':where(.dcms-tile-caption){position:absolute;inset-inline:0;bottom:0;padding:1.5rem .75rem .75rem;background:linear-gradient(transparent,rgba(0,0,0,.65));color:#fff;font-size:.9rem;font-weight:600;}',
      ':where(.dcms-list){list-style:none;margin:0;padding:0;display:flex;flex-direction:column;gap:.75rem;}',
      ':where(.dcms-row){display:flex;flex-direction:column;gap:.25rem;padding-bottom:.75rem;border-bottom:1px solid ' + border + ';}',
      ':where(.dcms-row-media){flex-direction:row;align-items:flex-start;gap:' + gap + ';}',
      ':where(.dcms-row-media img){width:6rem;flex:none;aspect-ratio:4/3;object-fit:cover;border-radius:' + radius + ';}',
      ':where(.dcms-row-title){font-weight:600;display:block;}',
      ':where(.dcms-row-text){color:' + muted + ';font-size:.95rem;}',
      ':where(.dcms-row-meta){color:' + muted + ';font-size:.8rem;display:block;}',
      ':where(.dcms-feature-item){display:grid;gap:1.5rem;align-items:center;grid-template-columns:repeat(auto-fit,minmax(18rem,1fr));margin-bottom:' + gap + ';}',
      ':where(.dcms-feature-item img){width:100%;aspect-ratio:16/9;object-fit:cover;border-radius:' + radius + ';}',
      ':where(.dcms-article){max-width:48rem;margin:0 auto;}',
      ':where(.dcms-article-title){font-family:var(--dcms-font-heading,inherit);font-size:2rem;margin:0 0 1rem;}',
      ':where(.dcms-article-meta){color:' + muted + ';font-size:.9rem;margin:0 0 1rem;}',
      ':where(.dcms-article-img){width:100%;border-radius:' + radius + ';margin:0 0 1rem;display:block;}',
      ':where(.dcms-media){width:100%;border-radius:' + radius + ';display:block;}',
      ':where(.dcms-media-embed){aspect-ratio:16/9;height:auto;border:0;}',
      ':where(.dcms-downloads){list-style:none;margin:0;padding:0;display:flex;flex-direction:column;gap:.5rem;}',
      ':where(.dcms-download a){display:flex;align-items:center;gap:.5rem;padding:.5rem .75rem;border:1px solid ' + border + ';border-radius:' + radius + ';color:var(--dcms-color-brand,#2563eb);text-decoration:none;}',
      ':where(.dcms-tags){display:flex;flex-wrap:wrap;gap:.25rem;}',
      ':where(.dcms-tag){padding:.15em .6em;border-radius:999px;background:var(--dcms-color-surface-sunken,#f1f5f9);color:' + muted + ';font-size:.8rem;}',
      ':where(.dcms-empty){color:' + muted + ';font-size:.95rem;padding:1rem 0;}',
      '@media (max-width:640px){:where(.dcms-collection[data-columns]){grid-template-columns:minmax(0,1fr);}}',
    ].join('');
    document.head.appendChild(style);
  }

  function linked(html, href, className) {
    return href ? '<a class="' + className + '" href="' + esc(href) + '">' + html + '</a>' : html;
  }

  function cardHtml(item, props) {
    var s = slotsOf(item, props);
    var parts = ['<article class="dcms-card" data-variant="' + esc(props.cardVariant || 'outline') + '" data-hover="lift">'];
    if (s.image) parts.push('<img class="dcms-card-img" src="' + esc(s.image) + '" alt="' + esc(s.title) + '" loading="lazy" />');
    parts.push('<div class="dcms-card-body">');
    if (s.meta) parts.push('<p class="dcms-card-meta">' + esc(s.meta) + '</p>');
    if (s.title) parts.push('<h3 class="dcms-card-title">' + esc(s.title) + '</h3>');
    if (s.body) parts.push('<p class="dcms-card-text">' + esc(s.body) + '</p>');
    parts.push(tagsHtml(s.tags));
    parts.push('</div></article>');
    return linked(parts.join(''), s.link, 'dcms-card-link');
  }

  function tileHtml(item, props) {
    var s = slotsOf(item, props);
    var inner = '<img src="' + esc(s.image) + '" alt="' + esc(s.title) + '" loading="lazy" />' +
      (s.title ? '<span class="dcms-tile-caption">' + esc(s.title) + '</span>' : '');
    return s.link
      ? '<a class="dcms-tile" href="' + esc(s.link) + '">' + inner + '</a>'
      : '<figure class="dcms-tile">' + inner + '</figure>';
  }

  // The wrapper every multi-item layout shares, carrying columns and arrangement.
  function collectionHtml(items, props, inner) {
    var attrs = '';
    if (props.columns) attrs += ' data-columns="' + esc(props.columns) + '"';
    if (props.arrangement && props.arrangement !== 'grid') attrs += ' data-layout="' + esc(props.arrangement) + '"';
    return '<div class="dcms-collection"' + attrs + '>' + items.map(inner).join('') + '</div>';
  }

  function rowHtml(item, props) {
    var s = slotsOf(item, props);
    var inner = (s.meta ? '<span class="dcms-row-meta">' + esc(s.meta) + '</span>' : '') +
      '<span class="dcms-row-title">' + esc(s.title || '(untitled)') + '</span>' +
      (s.body ? '<span class="dcms-row-text">' + esc(s.body) + '</span>' : '');
    return '<li class="dcms-row">' + (s.link ? '<a href="' + esc(s.link) + '">' + inner + '</a>' : inner) + '</li>';
  }

  function compactHtml(item, props) {
    var s = slotsOf(item, props);
    var text = '<span>' + (s.meta ? '<span class="dcms-row-meta">' + esc(s.meta) + '</span>' : '') +
      '<span class="dcms-row-title">' + esc(s.title || '(untitled)') + '</span></span>';
    var inner = (s.image ? '<img src="' + esc(s.image) + '" alt="' + esc(s.title) + '" loading="lazy" />' : '') + text;
    return '<li class="dcms-row dcms-row-media">' +
      (s.link ? '<a href="' + esc(s.link) + '">' + inner + '</a>' : inner) + '</li>';
  }

  function listHtml(items, props, inner) {
    return '<ul class="dcms-list" data-style="none">' + items.map(function (item) {
      return inner(item, props);
    }).join('') + '</ul>';
  }

  function featureItemHtml(item, props) {
    var s = slotsOf(item, props);
    var out = ['<article class="dcms-feature-item">'];
    if (s.image) out.push('<img src="' + esc(s.image) + '" alt="' + esc(s.title) + '" loading="lazy" />');
    out.push('<div>');
    if (s.meta) out.push('<span class="dcms-row-meta">' + esc(s.meta) + '</span>');
    if (s.title) out.push('<h3>' + esc(s.title) + '</h3>');
    if (s.body) out.push('<p>' + esc(s.body) + '</p>');
    if (s.link) out.push('<a class="dcms-button" data-variant="link" href="' + esc(s.link) + '">' + esc(props.linkLabel || 'Read more') + '</a>');
    out.push('</div></article>');
    return out.join('');
  }

  function articleHtml(item, props) {
    var s = slotsOf(item, props);
    var out = ['<article class="dcms-article">'];
    if (s.title) out.push('<h1 class="dcms-article-title">' + esc(s.title) + '</h1>');
    if (s.meta) out.push('<p class="dcms-article-meta">' + esc(s.meta) + '</p>');
    if (s.image) out.push('<img class="dcms-article-img" src="' + esc(s.image) + '" alt="' + esc(s.title) + '" />');
    if (s.html) {
      var rich = document.createElement('div');
      cleanInto(rich, s.html);
      out.push('<div class="dcms-article-body">' + rich.innerHTML + '</div>');
    } else if (s.body) out.push('<div class="dcms-article-body">' + esc(s.body) + '</div>');
    out.push(tagsHtml(s.tags));
    out.push('</article>');
    return out.join('');
  }

  function mediaPlayerHtml(items, tag, props) {
    return collectionHtml(items, props, function (item) {
      var s = slotsOf(item, props);
      var out = ['<div class="dcms-card" data-variant="outline"><div class="dcms-card-body">'];
      // The card cannot be a link — it holds a player, and wrapping controls in
      // an anchor makes every click a navigation. The title is the way through.
      if (s.title) out.push('<h3 class="dcms-card-title">' + linked(esc(s.title), s.link, 'dcms-card-link') + '</h3>');
      if (s.meta) out.push('<p class="dcms-card-meta">' + esc(s.meta) + '</p>');
      var embed = tag === 'video' ? youtubeEmbed(s.media) : null;
      if (embed) {
        out.push('<iframe class="dcms-media dcms-media-embed" src="' + esc(embed) + '" title="' + esc(s.title || 'Video') +
          '" loading="lazy" allow="accelerometer; encrypted-media; gyroscope; picture-in-picture; fullscreen" allowfullscreen' +
          ' referrerpolicy="strict-origin-when-cross-origin"></iframe>');
      } else if (s.media) {
        out.push('<' + tag + ' class="dcms-media" controls preload="metadata" src="' + esc(tag === 'audio' ? playable(s.media) : s.media) + '"></' + tag + '>');
      }
      out.push('</div></div>');
      return out.join('');
    });
  }

  function downloadsHtml(items, props) {
    return '<ul class="dcms-downloads">' + items.map(function (item) {
      var s = slotsOf(item, props);
      var label = s.title || s.media;
      return '<li class="dcms-download"><a href="' + esc(s.media) + '" download>' + esc(label) +
        (s.meta ? '<span class="dcms-row-meta">' + esc(s.meta) + '</span>' : '') + '</a></li>';
    }).join('') + '</ul>';
  }

  // Layout by type, for pages published before the builder offered the choice.
  var TYPE_LAYOUT = {
    ArticleView: 'article',
    VideoPlayer: 'video',
    AudioPlayer: 'audio',
    DownloadList: 'downloads',
    GalleryGrid: 'tiles',
  };
  var LAYOUTS = ['cards', 'tiles', 'list', 'compact', 'feature', 'article', 'video', 'audio', 'downloads'];

  function layoutOf(type, props) {
    var requested = props && props.layout;
    if (LAYOUTS.indexOf(requested) !== -1) return requested;
    return TYPE_LAYOUT[type] || 'cards';
  }

  function renderBody(type, props, items) {
    if (!items.length) {
      return '<p class="dcms-empty">' + esc((props && props.emptyText) || 'No content published yet.') + '</p>';
    }
    switch (layoutOf(type, props)) {
      case 'article':
        return articleHtml(items[0], props);
      case 'tiles':
        return collectionHtml(items, props, function (item) {
          return tileHtml(item, props);
        });
      case 'list':
        return listHtml(items, props, rowHtml);
      case 'compact':
        return listHtml(items, props, compactHtml);
      case 'feature':
        return items.map(function (item) {
          return featureItemHtml(item, props);
        }).join('');
      case 'video':
        return mediaPlayerHtml(items, 'video', props);
      case 'audio':
        return mediaPlayerHtml(items, 'audio', props);
      case 'downloads':
        return downloadsHtml(items, props);
      default:
        return collectionHtml(items, props, function (item) {
          return cardHtml(item, props);
        });
    }
  }

  // The heading, its supporting line and the "see all" link, as one row — so the
  // link sits beside the heading rather than orphaned under the last card.
  function headHtml(props) {
    var heading = props.heading ? '<h2 class="dcms-heading">' + esc(props.heading) + '</h2>' : '';
    var sub = props.subheading ? '<p class="dcms-section-lead">' + esc(props.subheading) + '</p>' : '';
    var more = props.moreLabel && props.moreHref
      ? '<a class="dcms-more" href="' + esc(props.moreHref) + '">' + esc(props.moreLabel) + '</a>'
      : '';
    if (!heading && !sub && !more) return '';
    return '<div class="dcms-collection-head"><div>' + heading + sub + '</div>' + more + '</div>';
  }

  /* ------------------------------------------------------------------ *
   * Tenant-authored components.
   *
   * A component the author built in the component builder ships its template
   * with the page, in a JSON registry the assembler embeds, and renders here by
   * walking the template's binding attributes. This is a second implementation
   * of packages/gjs-blocks/src/render.ts — that one runs in the admin bundle,
   * this one ships to every site and must stay dependency-free ES5 — so a change
   * to either belongs in both. runtimeParity.test.ts fails when the two stop
   * agreeing about the vocabulary below.
   *
   * Values land as text nodes and attribute values, never as markup, so a field
   * holding a `<script>` renders as the characters `<script>`. The one exception
   * is the `html` target, which is opt-in for exactly that reason.
   * ------------------------------------------------------------------ */

  var BIND_ATTR = 'data-dcms-bind';
  var REPEAT_ATTR = 'data-dcms-repeat';
  var IF_ATTR = 'data-dcms-if';
  var UNLESS_ATTR = 'data-dcms-unless';
  var FORMAT_ATTR = 'data-dcms-format';
  var TRUNCATE_ATTR = 'data-dcms-truncate';
  var PREFIX_ATTR = 'data-dcms-prefix';
  var SUFFIX_ATTR = 'data-dcms-suffix';
  var FALLBACK_ATTR = 'data-dcms-fallback';
  var EMPTY_ATTR = 'data-dcms-empty';
  var RENDERED_ATTR = 'data-dcms-rendered';
  var TEMPLATE_ATTRS = [
    BIND_ATTR, REPEAT_ATTR, IF_ATTR, UNLESS_ATTR, FORMAT_ATTR,
    TRUNCATE_ATTR, PREFIX_ATTR, SUFFIX_ATTR, FALLBACK_ATTR, EMPTY_ATTR,
  ];
  // Longest-first, so `style:background-image` is not read as `style`.
  var BIND_TARGETS = ['style:background-image', 'text', 'html', 'src', 'href', 'alt', 'title', 'class'];
  var MEDIA_TARGETS = { src: 1, 'style:background-image': 1 };

  // The registry the assembler embeds: component name → definition.
  var componentRegistry = null;

  function components() {
    if (componentRegistry) return componentRegistry;
    var el = document.getElementById('dcms-components');
    componentRegistry = (el && parseJSON(el.textContent, null)) || {};
    return componentRegistry;
  }

  function definitionFor(type) {
    if (type.indexOf('custom:') !== 0) return null;
    return components()[type.slice('custom:'.length)] || null;
  }

  function parseBind(value) {
    var trimmed = String(value || '').trim();
    if (!trimmed) return null;
    for (var i = 0; i < BIND_TARGETS.length; i++) {
      var target = BIND_TARGETS[i];
      if (trimmed.indexOf(target + ':') === 0) {
        return { target: target, source: trimmed.slice(target.length + 1).trim() };
      }
    }
    return trimmed.indexOf(':') === -1 ? { target: 'text', source: trimmed } : null;
  }

  function isBlank(value) {
    if (value == null || value === '' || value === false) return true;
    return Array.isArray(value) && value.length === 0;
  }

  // The item slots a `#source` reads off the envelope rather than the content.
  var META_SOURCES = { id: 1, slug: 1, value: 1 };

  // Three namespaces, told apart by a sigil rather than by lookup order: a
  // content type may have a field called `heading` and a component a prop called
  // `heading`, and preferring one silently would make the other unreachable.
  //
  // `ctx` is { item, index, count } — the position travels with the item because
  // a nested repeat iterates an array on the item above it, and `#index` inside
  // it must count that array rather than the outer one.
  function resolveSource(source, ctx, props) {
    if (source.charAt(0) === '@') return props[source.slice(1)];
    if (source.charAt(0) === '#') return resolveMeta(source.slice(1), ctx);
    if (!ctx.item) return undefined;
    return readField(ctx.item.data || ctx.item, source);
  }

  // The positional sources exist because a list template otherwise has no way to
  // say "the first one is the big card" or to stripe its rows. Most are booleans
  // meant for data-dcms-if / data-dcms-unless; `#parity` is the one that reads
  // well as a value, in a `class` binding. Mirrors resolveMeta() in render.ts.
  function resolveMeta(key, ctx) {
    var index = ctx.index;
    var count = ctx.count;
    if (key === 'index') return index;
    if (key === 'number') return index + 1;
    if (key === 'count') return count;
    if (key === 'first') return index === 0;
    if (key === 'last') return count > 0 && index === count - 1;
    if (key === 'even') return index % 2 === 0;
    if (key === 'odd') return index % 2 === 1;
    if (key === 'parity') return index % 2 === 0 ? 'even' : 'odd';
    return META_SOURCES[key] && ctx.item ? ctx.item[key] : undefined;
  }

  function formatBound(el, target, value) {
    var explicit = el.getAttribute(FORMAT_ATTR);
    if (explicit === 'media' || (MEDIA_TARGETS[target] && explicit !== 'raw')) return mediaUrl(value);
    if (explicit === 'date') return formatMeta(value);

    var text = Array.isArray(value) ? value.join(', ') : String(value);
    // A date in a text slot is formatted for the reader; a date in an href is a
    // value the browser has to keep verbatim. `raw` turns the guess off.
    var readable = target === 'text' || target === 'html';
    var formatted = readable && explicit !== 'raw' ? formatMeta(text) : text;
    if (target !== 'html') formatted = plainText(formatted);
    var limit = Number(el.getAttribute(TRUNCATE_ATTR) || 0) || 0;
    return limit ? truncate(formatted, limit) : formatted;
  }

  function applyBind(el, spec, ctx, props) {
    var parsed = parseBind(spec);
    if (!parsed) return;

    var raw = resolveSource(parsed.source, ctx, props);
    var fallback = el.getAttribute(FALLBACK_ATTR) || '';
    var text = isBlank(raw) ? fallback : formatBound(el, parsed.target, raw);

    // An empty binding leaves the element exactly as the author drew it: a
    // button still says "Read more", an image keeps its placeholder rather than
    // becoming a broken one. Removing it is what data-dcms-if is for.
    if (!text) return;

    var prefix = el.getAttribute(PREFIX_ATTR) || '';
    var suffix = el.getAttribute(SUFFIX_ATTR) || '';
    if (prefix || suffix) text = prefix + text + suffix;

    if (parsed.target === 'text') el.textContent = text;
    // A `@prop` is the page author's own; anything else is what somebody typed into an item.
    else if (parsed.target === 'html' && parsed.source.charAt(0) === '@') el.innerHTML = text;
    else if (parsed.target === 'html') cleanInto(el, text);
    else if (parsed.target === 'style:background-image') el.style.backgroundImage = 'url("' + text.replace(/"/g, '%22') + '")';
    else if (parsed.target === 'class') {
      var classes = text.split(/\s+/);
      for (var i = 0; i < classes.length; i++) if (classes[i]) el.className += ' ' + classes[i];
    } else el.setAttribute(parsed.target, parsed.target === 'href' || parsed.target === 'src' ? safeUrl(text) : text);
  }

  function passesCondition(el, ctx, props) {
    var ifSource = el.getAttribute(IF_ATTR);
    if (ifSource && isBlank(resolveSource(ifSource, ctx, props))) return false;
    var unlessSource = el.getAttribute(UNLESS_ATTR);
    if (unlessSource && !isBlank(resolveSource(unlessSource, ctx, props))) return false;
    return true;
  }

  // `skipRepeated` stops the ambient pass from touching what the repeat pass
  // rendered: those clones hold their own item, and re-binding them against the
  // ambient one shows the same post in every card.
  function applyBindings(root, ctx, props, skipRepeated) {
    var candidates = [];
    if (root.getAttribute(BIND_ATTR) || root.getAttribute(IF_ATTR) || root.getAttribute(UNLESS_ATTR)) {
      candidates.push(root);
    }
    var found = root.querySelectorAll('[' + BIND_ATTR + '],[' + IF_ATTR + '],[' + UNLESS_ATTR + ']');
    for (var i = 0; i < found.length; i++) {
      if (skipRepeated && closestAttr(found[i], RENDERED_ATTR)) continue;
      candidates.push(found[i]);
    }

    for (var j = 0; j < candidates.length; j++) {
      var el = candidates[j];
      // A parent removed by its own condition took its children with it.
      if (el !== root && !root.contains(el)) continue;
      if (!passesCondition(el, ctx, props)) {
        if (el.parentNode) el.parentNode.removeChild(el);
        continue;
      }
      var bind = el.getAttribute(BIND_ATTR);
      if (bind) applyBind(el, bind, ctx, props);
    }
  }

  // Element.closest is not universal enough to rely on for a published page.
  function closestAttr(el, attr) {
    for (var node = el; node && node.nodeType === 1; node = node.parentNode) {
      if (node.getAttribute(attr) !== null) return node;
    }
    return null;
  }

  function stripTemplateAttrs(root) {
    var selector = [];
    for (var i = 0; i < TEMPLATE_ATTRS.length; i++) selector.push('[' + TEMPLATE_ATTRS[i] + ']');
    var targets = [root];
    var found = root.querySelectorAll(selector.join(',') + ',[' + RENDERED_ATTR + ']');
    for (var j = 0; j < found.length; j++) targets.push(found[j]);
    for (var k = 0; k < targets.length; k++) {
      for (var a = 0; a < TEMPLATE_ATTRS.length; a++) targets[k].removeAttribute(TEMPLATE_ATTRS[a]);
      targets[k].removeAttribute(RENDERED_ATTR);
    }
  }

  // The repeats directly inside `root` — the ones not already contained by
  // another repeat. The inner ones are expanded again inside each clone, against
  // the item that clone holds, which is what makes a crew list inside an event
  // card show that event's crew instead of the same names under every event.
  function outermostRepeats(root) {
    var all = root.querySelectorAll('[' + REPEAT_ATTR + ']');
    var out = [];
    for (var i = 0; i < all.length; i++) {
      var nested = false;
      for (var j = 0; j < all.length; j++) {
        if (all[j] !== all[i] && all[j].contains(all[i])) { nested = true; break; }
      }
      if (!nested) out.push(all[i]);
    }
    return out;
  }

  // Whatever a repeat's source resolved to, as a list of items. Primitives are
  // wrapped so a repeat over an array of strings can still bind them, via
  // `#value`. Mirrors asItems() in render.ts.
  function asItems(value) {
    if (value == null || value === '') return [];
    var list = Array.isArray(value) ? value : [value];
    var out = [];
    for (var i = 0; i < list.length; i++) {
      var entry = list[i];
      out.push(entry !== null && typeof entry === 'object' ? entry : { value: entry });
    }
    return out;
  }

  // An [data-dcms-empty] sibling of a repeat is *that repeat's* empty state, so
  // it is settled here rather than by the component-wide pass. Dropping the
  // attribute is how a kept marker says it has been decided.
  function claimEmptyMarkers(parent, isEmpty) {
    var children = [];
    for (var i = 0; i < parent.children.length; i++) children.push(parent.children[i]);
    for (var k = 0; k < children.length; k++) {
      if (children[k].getAttribute(EMPTY_ATTR) === null) continue;
      if (isEmpty) children[k].removeAttribute(EMPTY_ATTR);
      else if (children[k].parentNode) children[k].parentNode.removeChild(children[k]);
    }
  }

  // Expand every repeat under `root`, recursively. `items` is the component's
  // own fetched list and is only meaningful at the top level: a bare
  // data-dcms-repeat there means "once per fetched item". A repeat carrying a
  // source (`data-dcms-repeat="crew"`, `data-dcms-repeat="@names"`) iterates that
  // value on whichever item is in scope, at any depth.
  // Mirrors expandRepeats() in render.ts.
  function expandRepeats(root, ctx, items, props) {
    var repeats = outermostRepeats(root);
    for (var r = 0; r < repeats.length; r++) {
      var template = repeats[r];
      var parent = template.parentNode;
      if (!parent) continue;

      var source = (template.getAttribute(REPEAT_ATTR) || '').trim();
      var list = source ? asItems(resolveSource(source, ctx, props)) : (items || []);
      template.removeAttribute(REPEAT_ATTR);

      for (var i = 0; i < list.length; i++) {
        var clone = template.cloneNode(true);
        var child = { item: list[i], index: i, count: list.length };
        // Inner repeats first: binding the clone before expanding them would
        // fill the inner template's single row and copy that one row per entry.
        expandRepeats(clone, child, null, props);
        applyBindings(clone, child, props, true);
        clone.setAttribute(RENDERED_ATTR, '');
        parent.insertBefore(clone, template);
      }

      claimEmptyMarkers(parent, list.length === 0);
      parent.removeChild(template);
    }
  }

  function renderTemplate(template, items, props) {
    var holder = document.createElement('div');
    holder.innerHTML = template;

    // The template's root is the component's own wrapper, which the placeholder
    // element already is — rendering it would nest a second wrapper on every
    // hydration, and the canvas would be one level shallower than the page.
    var root = holder.children.length === 1 ? holder.children[0] : holder;
    var ambient = { item: items[0], index: 0, count: items.length };

    expandRepeats(root, ambient, items, props);

    // Everything outside the repeats resolves against the first item — which is
    // all a detail view is, and what a list's heading usually wants.
    applyBindings(root, ambient, props, true);

    var markers = root.querySelectorAll('[' + EMPTY_ATTR + ']');
    for (var m = markers.length - 1; m >= 0; m--) {
      if (items.length && markers[m].parentNode) markers[m].parentNode.removeChild(markers[m]);
    }

    stripTemplateAttrs(root);
    return root === holder ? root.innerHTML : root.outerHTML;
  }

  function render(el, type, props, items) {
    var definition = definitionFor(type);
    if (definition) {
      el.innerHTML = renderTemplate(definition.template, items, props || {});
      el.setAttribute('data-dcms-hydrated', 'true');
      return;
    }
    injectStylesOnce();
    el.innerHTML = headHtml(props || {}) + renderBody(type, props || {}, items);
    el.setAttribute('data-dcms-hydrated', 'true');
  }

  // Which item a detail component shows: an explicitly pinned slug, else the last
  // segment of the page URL — the convention a /blog/my-post route implies.
  function itemSlugFor(query) {
    if (query.itemSlug) return String(query.itemSlug);
    var parts = (location.pathname || '').split('/').filter(Boolean);
    var last = parts.length ? parts[parts.length - 1] : '';
    return last.replace(/\.html?$/i, '');
  }

  function fetchBinding(binding, type) {
    var slug = binding.instanceSlug || (binding.source && binding.source.instanceSlug);
    var query = binding.query || (binding.source && binding.source.query) || {};
    var contentType = query.contentType || query.type || CONTENT_TYPE[type];
    if (!slug || !contentType) return Promise.resolve([]);

    var url = '/api/' + encodeURIComponent(slug) + '/' + encodeURIComponent(contentType);
    var qs = ['render=html']; // Markdown fields as HTML

    // A binding that fills a single prop is a detail view: it wants one item by
    // slug, not the first page of a list.
    if (binding.propPath === 'item') {
      var itemSlug = itemSlugFor(query);
      if (!itemSlug) return Promise.resolve([]);
      url += '/' + encodeURIComponent(itemSlug);
    } else {
      if (query.pageSize) qs.push('pageSize=' + encodeURIComponent(query.pageSize));
      if (query.page) qs.push('page=' + encodeURIComponent(query.page));
    }
    url += '?' + qs.join('&');

    return fetch(url, { headers: { Accept: 'application/json' }, credentials: 'same-origin' })
      .then(function (res) {
        if (!res.ok) throw new Error('HTTP ' + res.status);
        return res.json();
      })
      .then(function (payload) {
        if (Array.isArray(payload)) return payload;
        if (payload && Array.isArray(payload.items)) return payload.items;
        return payload ? [payload] : [];
      });
  }

  function hydrate(el) {
    var type = el.getAttribute('data-dcms-component') || '';
    var props = parseJSON(el.getAttribute('data-dcms-props'), {});
    var bindings = parseJSON(el.getAttribute('data-dcms-bindings'), []);
    if (!bindings.length) return;

    fetchBinding(bindings[0], type)
      .then(function (items) {
        render(el, type, props, items);
      })
      .catch(function () {
        injectStylesOnce();
        el.innerHTML = headHtml(props || {}) +
          '<p class="dcms-empty">Content is temporarily unavailable.</p>';
      });
  }

  // Anonymous pageview beacon. Posts to the same-origin collect endpoint, which
  // resolves the tenant (host) and its analytics instance server-side; it 202s
  // even when analytics is disabled, so this never surfaces an error. A per-tab
  // session id lets the backend derive a (hashed) visitor without cookies.
  function sessionId() {
    try {
      var k = 'dcms-sid';
      var v = sessionStorage.getItem(k);
      if (!v) {
        v = (Date.now().toString(36) + Math.random().toString(36).slice(2, 10));
        sessionStorage.setItem(k, v);
      }
      return v;
    } catch (e) {
      return null;
    }
  }

  // --- Cookie consent -----------------------------------------------------
  //
  // The only thing this runtime stores is a per-visit id used to derive an
  // anonymous visitor. That is analytics storage, not strictly-necessary storage,
  // so by default nothing is written and no beacon is sent until the visitor says
  // yes. The site's own policy travels with the page (see
  // StaticSiteAssembler.ConsentConfigId); a site whose owner has established they
  // do not need consent can set mode "off" in site.json.

  var CONSENT_KEY = 'dcms-consent';
  var consentPolicy = null;
  var consentState = null;

  function policy() {
    if (consentPolicy) return consentPolicy;
    var el = document.getElementById('dcms-consent');
    consentPolicy = (el && parseJSON(el.textContent, null)) || { mode: 'banner' };
    return consentPolicy;
  }

  // Answers persist across visits, so localStorage rather than sessionStorage —
  // being asked again on every visit is exactly what makes banners hated.
  function storedConsent() {
    if (consentState !== null) return consentState;
    try {
      consentState = localStorage.getItem(CONSENT_KEY);
    } catch (e) {
      // Storage blocked entirely (private mode, cookies off). Treat that as a
      // refusal: we cannot record an answer, so we must not assume one.
      consentState = 'denied';
    }
    return consentState;
  }

  function setConsent(value) {
    consentState = value;
    try {
      localStorage.setItem(CONSENT_KEY, value);
    } catch (e) {
      /* nothing to do — the in-memory value still governs this page */
    }
  }

  // Whether this site records anything at all. Stamped at publish time from the
  // tenant's plugin state — a site with analytics switched off has nothing to ask
  // consent for, and greeting its visitors with a cookie banner would be theatre.
  function analyticsConfigured() {
    return policy().analytics !== false;
  }

  function analyticsAllowed() {
    if (!analyticsConfigured()) return false;
    return policy().mode === 'off' || storedConsent() === 'granted';
  }

  // The site's Google Analytics Measurement ID, from the Google Analytics plugin
  // (GET /api/ga/config, answered for the site site-host resolved). Null when the
  // site has none — then nothing of Google's is ever loaded.
  var gaId = null;

  // Asked at runtime rather than stamped at publish, so changing the ID or turning
  // the plugin off reaches this page without a republish. The answer is cached by
  // the browser for a few minutes, so a visitor browsing pages asks once.
  function loadGaConfig(done) {
    try {
      fetch('/api/ga/config', { headers: { Accept: 'application/json' }, credentials: 'same-origin' })
        .then(function (res) { return res.ok ? res.json() : {}; })
        .then(function (body) {
          gaId = body && typeof body.measurementId === 'string' && /^G-[A-Z0-9]{4,20}$/.test(body.measurementId)
            ? body.measurementId
            : null;
        }, function () { gaId = null; })
        .then(done, done);
    } catch (e) {
      done();
    }
  }

  // Google's tag (gtag.js), loaded at most once and only once the visitor has said
  // yes: basic consent mode, so a visitor who declines or never answers sends
  // Google nothing at all. Page views come from GA itself (its own initial
  // page_view); the DCMS beacon is never forwarded, so neither system counts a
  // view twice. A gtag the author already pasted into the head is left alone.
  var gaLoaded = false;

  function loadGa(id) {
    if (gaLoaded || window.gtag || navigator.webdriver) return;
    gaLoaded = true;
    window.dataLayer = window.dataLayer || [];
    window.gtag = function () { window.dataLayer.push(arguments); };
    window.gtag('consent', 'default', {
      analytics_storage: 'granted',
      ad_storage: 'denied',
      ad_user_data: 'denied',
      ad_personalization: 'denied',
    });
    window.gtag('js', new Date());
    window.gtag('config', id);
    var tag = document.createElement('script');
    tag.async = true;
    tag.src = 'https://www.googletagmanager.com/gtag/js?id=' + encodeURIComponent(id);
    document.head.appendChild(tag);
  }

  function consentBannerNeeded() {
    return (analyticsConfigured() || gaId !== null) &&
      policy().mode !== 'off' &&
      storedConsent() !== 'granted' &&
      storedConsent() !== 'denied';
  }

  function showConsentBanner(onGranted) {
    var p = policy();
    var bar = document.createElement('div');
    bar.className = 'dcms-consent';
    bar.setAttribute('role', 'dialog');
    bar.setAttribute('aria-live', 'polite');
    bar.setAttribute('aria-label', 'Cookie notice');

    var text = document.createElement('p');
    // "Anonymous" stops being true once Google is involved, so the default copy says
    // who is asking. An owner's own message always wins.
    text.textContent = p.message || (gaId
      ? 'We use analytics, including Google Analytics, to understand how this site is used. Nothing is stored or sent until you accept.'
      : 'We use anonymous analytics to understand how this site is used. No data is stored until you accept.');
    bar.appendChild(text);

    if (p.policyUrl) {
      var link = document.createElement('a');
      link.href = p.policyUrl;
      link.textContent = p.policyLabel || 'Privacy policy';
      text.appendChild(document.createTextNode(' '));
      text.appendChild(link);
    }

    var actions = document.createElement('div');
    actions.className = 'dcms-consent-actions';

    var decline = document.createElement('button');
    decline.type = 'button';
    decline.className = 'dcms-consent-decline';
    decline.textContent = p.declineLabel || 'Decline';
    decline.addEventListener('click', function () {
      setConsent('denied');
      bar.remove();
    });

    var accept = document.createElement('button');
    accept.type = 'button';
    accept.className = 'dcms-consent-accept';
    accept.textContent = p.acceptLabel || 'Accept';
    accept.addEventListener('click', function () {
      setConsent('granted');
      bar.remove();
      onGranted();
    });

    // Decline first in the DOM so it is not the default focus target — an accept
    // button that catches a stray Enter is not consent.
    actions.appendChild(decline);
    actions.appendChild(accept);
    bar.appendChild(actions);

    injectConsentStyles();
    document.body.appendChild(bar);
  }

  var consentStylesInjected = false;

  function injectConsentStyles() {
    if (consentStylesInjected) return;
    consentStylesInjected = true;
    var css = document.createElement('style');
    // Deliberately neutral and theme-variable driven where the site defines them,
    // so the banner does not fight a tenant's design. Everything is scoped under
    // .dcms-consent, which a site can override in its own global.css.
    css.textContent =
      '.dcms-consent{position:fixed;left:1rem;right:1rem;bottom:1rem;z-index:2147483000;' +
      'display:flex;flex-wrap:wrap;align-items:center;gap:.75rem 1rem;' +
      'max-width:44rem;margin:0 auto;padding:.875rem 1rem;border-radius:.5rem;' +
      'background:var(--dcms-consent-bg,#111);color:var(--dcms-consent-fg,#fff);' +
      'box-shadow:0 8px 30px rgba(0,0,0,.25);font:400 .875rem/1.5 system-ui,sans-serif}' +
      '.dcms-consent p{margin:0;flex:1 1 16rem}' +
      '.dcms-consent a{color:inherit;text-underline-offset:2px}' +
      '.dcms-consent-actions{display:flex;gap:.5rem;margin-left:auto}' +
      '.dcms-consent button{cursor:pointer;border-radius:.375rem;padding:.4rem .9rem;' +
      'font:inherit;font-weight:600;border:1px solid currentColor;background:transparent;color:inherit}' +
      '.dcms-consent .dcms-consent-accept{background:var(--dcms-consent-fg,#fff);' +
      'color:var(--dcms-consent-bg,#111);border-color:transparent}' +
      '@media print{.dcms-consent{display:none}}';
    document.head.appendChild(css);
  }

  function send(type, path, props) {
    // Every beacon goes through here, so this is the single gate: nothing leaves
    // the page — and no session id is created — without consent. Automated
    // browsers (headless test runs, scrapers driving Chrome) say so and are not
    // visitors.
    if (!analyticsAllowed() || navigator.webdriver) return;
    var payload = {
      type: type,
      path: path,
      referrer: document.referrer || null,
      sessionId: sessionId(),
      props: props || null,
    };
    try {
      fetch('/api/collect', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
        credentials: 'same-origin',
        // The page may be unloading (pageleave, outbound click); without this the
        // browser cancels the request as it tears the document down.
        keepalive: true,
      }).catch(function () {});
    } catch (e) {
      /* best-effort */
    }
  }

  // The path INCLUDING its query string. The query is where utm_source and friends
  // live, and the server parses campaign attribution out of it; aggregation strips
  // it again, so top-pages does not fragment into one row per campaign link.
  function currentPath() {
    return (location.pathname || '/') + (location.search || '');
  }

  function sendPageview() {
    send('pageview', currentPath(), null);
  }

  // Outbound links and downloads: the two things a visitor does that a pageview
  // cannot record, because the destination is not ours to instrument. Delegated
  // from the document so links added later are covered without re-binding.
  var DOWNLOAD_EXT = /\.(pdf|zip|rar|7z|gz|tar|docx?|xlsx?|pptx?|csv|txt|rtf|dmg|exe|pkg|apk|mp3|mp4|wav|mov)$/i;

  function trackOutboundClicks() {
    document.addEventListener('click', function (e) {
      var el = e.target && e.target.closest ? e.target.closest('a[href]') : null;
      if (!el) return;
      var href = el.getAttribute('href') || '';
      if (!href || href.charAt(0) === '#' || href.indexOf('javascript:') === 0) return;

      var url;
      try {
        url = new URL(href, location.href);
      } catch (err) {
        return;
      }
      if (url.protocol !== 'http:' && url.protocol !== 'https:') return;

      if (url.host !== location.host) {
        send('outbound', currentPath(), { url: url.href });
      } else if (DOWNLOAD_EXT.test(url.pathname)) {
        send('download', currentPath(), { file: url.pathname });
      }
    }, true);
  }

  // How long the visitor actually stayed. Sent once, on the first time the page is
  // hidden (a tab switch, a navigation, closing the tab) — 'visibilitychange' is
  // the only signal that fires reliably on mobile, where 'unload' often does not.
  function trackEngagement() {
    var start = Date.now();
    var sent = false;
    document.addEventListener('visibilitychange', function () {
      if (sent || document.visibilityState !== 'hidden') return;
      sent = true;
      send('pageleave', currentPath(), { seconds: Math.round((Date.now() - start) / 1000) });
    });
  }

  function startAnalytics() {
    var granted = policy().mode === 'off' || storedConsent() === 'granted';
    if (granted && gaId) loadGa(gaId);
    if (analyticsAllowed()) {
      sendPageview();
      trackOutboundClicks();
      trackEngagement();
      return;
    }
    if (granted) return;
    if (consentBannerNeeded()) {
      // The pageview is sent on acceptance, so a visitor who says yes is still
      // counted for the page they said it on rather than only from the next one.
      showConsentBanner(startAnalytics);
    }
  }

  // --- Forms and visitor accounts ----------------------------------------
  //
  // Mirrors packages/gjs-blocks/src/specs/forms.ts and visitors.ts; the attribute names
  // are checked by runtimeParity.test.ts.
  //
  // A `.dcms-form` posts to its Forms instance (`data-instance` + `data-form`, on the
  // form or an ancestor), or — with `data-dcms-visitor="login|register"` — to its
  // VisitorAuth instance, which answers with tokens kept in this browser's storage.
  //
  // A gated section (`data-dcms-visitor-gate="signed-in|signed-out"`) is shown only in
  // that state. It is presentation, not access control: its content is in the page's
  // HTML for anyone who looks. Anything a visitor must not see without an account
  // belongs behind an API that checks their token.

  var VISITOR_FORM_ATTR = 'data-dcms-visitor';
  var VISITOR_GATE_ATTR = 'data-dcms-visitor-gate';
  var VISITOR_NAME_ATTR = 'data-dcms-visitor-name';
  var VISITOR_LOGOUT_ATTR = 'data-dcms-visitor-logout';
  var VISITOR_KEY = 'dcms.visitor.';

  function attrUp(el, name) {
    for (var node = el; node && node.getAttribute; node = node.parentElement) {
      var value = node.getAttribute(name);
      if (value) return value;
    }
    return null;
  }

  function readTokens(slug) {
    try {
      return parseJSON(localStorage.getItem(VISITOR_KEY + slug), null);
    } catch (e) {
      return null; // storage refused (private mode, blocked site data): signed out
    }
  }

  function writeTokens(slug, tokens) {
    try {
      if (tokens) {
        localStorage.setItem(VISITOR_KEY + slug, JSON.stringify(tokens));
        // Remembered so a page with only a Forms block still knows whose submission it is.
        localStorage.setItem(VISITOR_KEY + '_last', slug);
      } else {
        localStorage.removeItem(VISITOR_KEY + slug);
      }
    } catch (e) {
      /* the visitor stays signed in for this page only */
    }
  }

  function postJSON(url, body, token) {
    var headers = { 'Content-Type': 'application/json', Accept: 'application/json' };
    if (token) headers.Authorization = 'Bearer ' + token;
    return fetch(url, { method: 'POST', headers: headers, body: JSON.stringify(body || {}), credentials: 'same-origin' });
  }

  // A request as the signed-in visitor. An expired access token is renewed once with the
  // refresh token (which rotates) before giving up and signing the visitor out.
  function visitorFetch(slug, url, init) {
    var tokens = readTokens(slug);
    function attempt(access) {
      var options = init || {};
      var headers = options.headers || {};
      headers.Accept = 'application/json';
      if (access) headers.Authorization = 'Bearer ' + access;
      return fetch(url, { method: options.method || 'GET', headers: headers, body: options.body, credentials: 'same-origin' });
    }
    return attempt(tokens && tokens.accessToken).then(function (res) {
      if (res.status !== 401 || !tokens || !tokens.refreshToken) return res;
      return postJSON('/api/' + encodeURIComponent(slug) + '/refresh', { refreshToken: tokens.refreshToken }).then(function (r) {
        if (!r.ok) {
          writeTokens(slug, null);
          return res;
        }
        return r.json().then(function (fresh) {
          writeTokens(slug, fresh);
          return attempt(fresh.accessToken);
        });
      });
    });
  }

  function formValues(form) {
    var values = {};
    var fields = form.elements || [];
    for (var i = 0; i < fields.length; i++) {
      var field = fields[i];
      if (!field.name || field.disabled || field.type === 'submit' || field.type === 'button') continue;
      if (field.type === 'checkbox') values[field.name] = !!field.checked;
      else if (field.type === 'radio') {
        if (field.checked) values[field.name] = field.value;
      } else if (field.type === 'number') values[field.name] = field.value === '' ? null : Number(field.value);
      else values[field.name] = field.value === '' ? null : field.value;
    }
    return values;
  }

  function formStatus(form, message, isError) {
    var status = form.querySelector('.dcms-form-status');
    if (!status) {
      status = document.createElement('p');
      status.className = 'dcms-form-status';
      status.setAttribute('role', 'status');
      form.appendChild(status);
    }
    status.textContent = message;
    status.setAttribute('data-state', isError ? 'error' : 'ok');
  }

  function errorOf(res) {
    return res.json().then(
      function (body) {
        return (body && (body.error || body.title)) || 'Something went wrong. Please try again.';
      },
      function () {
        return 'Something went wrong. Please try again.';
      }
    );
  }

  function submitForm(form) {
    var slug = attrUp(form, 'data-instance');
    if (!slug) return;
    var kind = form.getAttribute(VISITOR_FORM_ATTR);
    var name = attrUp(form, 'data-form');
    var visitorForm = kind === 'login' || kind === 'register';
    if (!visitorForm && !name) return;

    var url = visitorForm
      ? '/api/' + encodeURIComponent(slug) + '/' + kind
      : '/api/' + encodeURIComponent(slug) + '/forms/' + encodeURIComponent(name);
    var button = form.querySelector('[type="submit"]');
    if (button) button.disabled = true;

    // A signed-in visitor's Forms submission carries their token, so the Forms plugin can
    // link it to their account and prefill what they left out.
    var visitorSlug = visitorForm ? null : firstVisitorSlug();
    var token = visitorSlug && readTokens(visitorSlug) ? readTokens(visitorSlug).accessToken : null;

    postJSON(url, formValues(form), token)
      .then(function (res) {
        if (!res.ok) {
          return errorOf(res).then(function (message) {
            formStatus(form, res.status === 401 ? 'Wrong email or password.' : message, true);
          });
        }
        var done = function () {
          var redirect = attrUp(form, 'data-redirect');
          if (redirect) {
            location.href = redirect;
            return;
          }
          form.reset();
          formStatus(form, attrUp(form, 'data-success') || 'Thank you.', false);
          if (visitorForm) applyVisitorGates(document);
        };
        if (!visitorForm) return done();
        return res.json().then(function (tokens) {
          writeTokens(slug, tokens);
          done();
        });
      })
      .catch(function () {
        formStatus(form, 'Could not reach the site. Check your connection and try again.', true);
      })
      .then(function () {
        if (button) button.disabled = false;
      });
  }

  function bindForms() {
    // Delegated, so forms rendered later (a hydrated component) are covered too.
    document.addEventListener('submit', function (e) {
      var form = e.target;
      if (!form || !form.classList || !form.classList.contains('dcms-form')) return;
      if (!attrUp(form, 'data-instance')) return;
      e.preventDefault();
      submitForm(form);
    });
    document.addEventListener('click', function (e) {
      var el = e.target && e.target.closest ? e.target.closest('[' + VISITOR_LOGOUT_ATTR + ']') : null;
      if (!el) return;
      e.preventDefault();
      var slug = attrUp(el, 'data-instance') || firstVisitorSlug();
      if (slug) writeTokens(slug, null);
      applyVisitorGates(document);
    });
  }

  function firstVisitorSlug() {
    var el = document.querySelector('[' + VISITOR_GATE_ATTR + '][data-instance],[' + VISITOR_FORM_ATTR + '][data-instance]');
    if (el) return el.getAttribute('data-instance');
    try {
      return localStorage.getItem(VISITOR_KEY + '_last');
    } catch (e) {
      return null;
    }
  }

  // Who is signed in, per instance, asked once per page (and again after a sign-in or out).
  var visitorCache = {};

  function currentVisitor(slug, fresh) {
    if (!fresh && visitorCache[slug]) return visitorCache[slug];
    var tokens = readTokens(slug);
    visitorCache[slug] = !tokens
      ? Promise.resolve(null)
      : visitorFetch(slug, '/api/' + encodeURIComponent(slug) + '/me').then(
          function (res) {
            return res.ok ? res.json() : null;
          },
          function () {
            return null;
          }
        );
    return visitorCache[slug];
  }

  function applyVisitorGates(root) {
    var gates = root.querySelectorAll('[' + VISITOR_GATE_ATTR + ']');
    var bySlug = {};
    for (var i = 0; i < gates.length; i++) {
      var slug = attrUp(gates[i], 'data-instance');
      if (!slug) continue;
      // Hidden until the answer is in, so a signed-out visitor never sees a flash of the
      // members' version (or a member the "please sign in" one).
      gates[i].hidden = true;
      (bySlug[slug] = bySlug[slug] || []).push(gates[i]);
    }
    Object.keys(bySlug).forEach(function (slug) {
      currentVisitor(slug, true).then(function (visitor) {
        var list = bySlug[slug];
        for (var j = 0; j < list.length; j++) {
          var want = list[j].getAttribute(VISITOR_GATE_ATTR);
          list[j].hidden = want === 'signed-out' ? !!visitor : !visitor;
          var names = list[j].querySelectorAll('[' + VISITOR_NAME_ATTR + ']');
          if (!visitor) continue;
          for (var k = 0; k < names.length; k++) {
            names[k].textContent = visitor.displayName || visitor.email || '';
          }
        }
      });
    });
  }

  // --- Enterprise users (User Authentication) ------------------------------
  //
  // Mirrors packages/gjs-blocks/src/specs/users.ts. Signing in is the edge's business: the
  // session is a cookie this page never reads, and /.edge/site/me says who it belongs to (404
  // on a site without User Authentication: nobody). Sections are cosmetic — the site's access
  // rules are what keep a page private — so they are hidden until the answer is in, then shown
  // or not; a sign-in link is sent back to the page it was clicked on. A sign-out link needs
  // nothing from here: the edge always signs out to "/", so it is a plain link.
  var USER_SIGNIN_ATTR = 'data-dcms-user-signin';
  var USER_GATE_ATTR = 'data-dcms-user-gate';
  var USER_NAME_ATTR = 'data-dcms-user-name';
  var userPromise = null;

  function currentUser() {
    if (!userPromise) {
      userPromise = fetch('/.edge/site/me', { credentials: 'same-origin', headers: { Accept: 'application/json' } }).then(
        function (res) {
          return res.ok ? res.json() : null;
        },
        function () {
          return null;
        }
      ).then(function (me) {
        return me && me.signedIn ? { name: me.name, email: me.email, groups: me.groups || [] } : null;
      });
    }
    return userPromise;
  }

  function signInUrl(returnUrl) {
    return '/.edge/site/signin?returnUrl=' + encodeURIComponent(returnUrl || location.pathname + location.search);
  }

  function applyUserGates(root) {
    var gates = root.querySelectorAll('[' + USER_GATE_ATTR + ']');
    var names = root.querySelectorAll('[' + USER_NAME_ATTR + ']');
    if (!gates.length && !names.length) return;
    for (var i = 0; i < gates.length; i++) gates[i].hidden = true;
    currentUser().then(function (user) {
      for (var j = 0; j < gates.length; j++) {
        var want = gates[j].getAttribute(USER_GATE_ATTR);
        gates[j].hidden = want === 'signed-out' ? !!user : !user;
      }
      if (user) for (var k = 0; k < names.length; k++) names[k].textContent = user.name || user.email || '';
    });
  }

  function bindUserLinks() {
    document.addEventListener('click', function (e) {
      var el = e.target && e.target.closest ? e.target.closest('[' + USER_SIGNIN_ATTR + ']') : null;
      if (!el) return;
      e.preventDefault();
      location.href = signInUrl();
    });
  }

  // The page's own API for custom code: contract operations and the visitor's session.
  function exposeApi() {
    window.dcms = window.dcms || {};
    window.dcms.contracts = {
      invoke: function (slug, contractId, operation, input) {
        return visitorFetch(slug, '/api/' + encodeURIComponent(slug) + '/_contracts/' +
          encodeURIComponent(contractId) + '/' + encodeURIComponent(operation), {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(input || {}),
        }).then(function (res) {
          if (res.status === 204) return null;
          if (!res.ok) return errorOf(res).then(function (m) { throw new Error(m); });
          return res.json();
        });
      },
    };
    // The signed-in enterprise user (User Authentication), as the edge knows them.
    window.dcms.user = {
      current: currentUser,
      signIn: function (returnUrl) {
        location.href = signInUrl(returnUrl);
      },
      signOut: function () {
        location.href = '/.edge/site/signout';
      },
    };
    window.dcms.visitor = {
      current: function (slug) {
        return currentVisitor(slug || firstVisitorSlug(), false);
      },
      signOut: function (slug) {
        writeTokens(slug || firstVisitorSlug(), null);
        applyVisitorGates(document);
      },
    };
  }

  // --- Page-aware navigation ----------------------------------------------
  //
  // Mirrors packages/gjs-blocks/src/nav.ts. A breadcrumb bar or a menu lives in
  // a shared region and is therefore the same markup on every page; the trail
  // and the "you are here" mark can only be resolved here, against the URL the
  // visitor actually asked for. Kept in step by runtimeParity.test.ts.

  var NAV_ATTR = 'data-dcms-nav';
  var HOME_LABEL_ATTR = 'data-home-label';
  var routeTable = null;

  function routes() {
    if (routeTable) return routeTable;
    var el = document.getElementById('dcms-routes');
    routeTable = (el && parseJSON(el.textContent, null)) || [];
    return routeTable;
  }

  function normalizePath(path) {
    var clean = (path || '/').split('?')[0].split('#')[0];
    clean = clean.replace(/index.html$/, '');
    if (clean.length > 1 && clean.charAt(clean.length - 1) === '/') clean = clean.slice(0, -1);
    return clean === '' ? '/' : clean;
  }

  function titleForPath(path) {
    var list = routes();
    for (var i = 0; i < list.length; i++) {
      if (normalizePath(list[i].path) === normalizePath(path)) return list[i].title;
    }
    return null;
  }

  function humanize(segment) {
    var words = decodeURIComponent(segment).replace(/[-_]+/g, ' ').trim();
    return words.charAt(0).toUpperCase() + words.slice(1);
  }

  function breadcrumbTrail(path, homeLabel) {
    var clean = normalizePath(path);
    var crumbs = [{ path: '/', label: titleForPath('/') || homeLabel || 'Home', current: clean === '/' }];
    if (clean === '/') return crumbs;

    var segments = clean.split('/');
    var walked = '';
    var real = [];
    for (var i = 0; i < segments.length; i++) if (segments[i]) real.push(segments[i]);
    for (var j = 0; j < real.length; j++) {
      walked += '/' + real[j];
      crumbs.push({
        path: walked,
        // An intermediate segment often has no page of its own, so the slug is
        // humanised rather than dropped — a trail with a gap reads as a bug.
        label: titleForPath(walked) || humanize(real[j]),
        current: j === real.length - 1,
      });
    }
    return crumbs;
  }

  function fillBreadcrumbs(el, path) {
    var list = el.querySelector('ol,ul') || el;
    var crumbs = breadcrumbTrail(path, el.getAttribute(HOME_LABEL_ATTR) || 'Home');
    list.innerHTML = '';
    for (var i = 0; i < crumbs.length; i++) {
      var item = document.createElement('li');
      if (crumbs[i].current) {
        item.setAttribute('aria-current', 'page');
        item.textContent = crumbs[i].label;
      } else {
        var link = document.createElement('a');
        link.setAttribute('href', crumbs[i].path);
        link.textContent = crumbs[i].label;
        item.appendChild(link);
      }
      list.appendChild(item);
    }
  }

  function markCurrent(el, path) {
    var here = normalizePath(path);
    var links = el.querySelectorAll('a[href]');
    for (var i = 0; i < links.length; i++) {
      var href = links[i].getAttribute('href') || '';
      // Only same-site paths can be "here"; an absolute URL never is.
      if (href.charAt(0) !== '/') continue;
      if (normalizePath(href) === here) links[i].setAttribute('aria-current', 'page');
      else links[i].removeAttribute('aria-current');
    }
  }

  function applyNav(root, path) {
    var nodes = root.querySelectorAll('[' + NAV_ATTR + ']');
    for (var i = 0; i < nodes.length; i++) {
      var kind = nodes[i].getAttribute(NAV_ATTR);
      if (kind === 'breadcrumbs') fillBreadcrumbs(nodes[i], path);
      else if (kind === 'menu') markCurrent(nodes[i], path);
    }
  }

  // Live Chat (#679): the plugin serves its widget at /api/{app}/widget.js. Load it once per app
  // the page places; the widget finds its host elements itself (packages/gjs-blocks LIVE_CHAT_ATTR).
  var LIVE_CHAT_ATTR = 'data-dcms-live-chat';
  var SLUG = /^[a-z0-9][a-z0-9-]{0,63}$/;

  // Chat (ADR 0038): the same for the community chat's client, /api/{app}/chat.js (CHAT_ATTR).
  var CHAT_ATTR = 'data-dcms-chat';

  function loadScripts(attr, file) {
    var hosts = document.querySelectorAll('[' + attr + ']');
    var loaded = {};
    for (var i = 0; i < hosts.length; i++) {
      var app = hosts[i].getAttribute('data-instance');
      if (!app || !SLUG.test(app) || loaded[app]) continue;
      loaded[app] = true;
      var script = document.createElement('script');
      script.src = '/api/' + app + file;
      script.async = true;
      script.setAttribute('data-dcms-loader', '');
      document.head.appendChild(script);
    }
  }

  function loadLiveChat() {
    loadScripts(LIVE_CHAT_ATTR, '/widget.js');
    loadScripts(CHAT_ATTR, '/chat.js');
  }

  function run() {
    // The banner and both trackers wait for the GA answer, so the consent decision
    // knows every provider the page has before it asks (or decides not to).
    loadGaConfig(startAnalytics);
    applyNav(document, location.pathname || '/');
    exposeApi();
    bindForms();
    bindUserLinks();
    loadLiveChat();
    applyVisitorGates(document);
    applyUserGates(document);
    var nodes = document.querySelectorAll('[data-dcms-component]');
    for (var i = 0; i < nodes.length; i++) hydrate(nodes[i]);
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', run);
  } else {
    run();
  }
})();
