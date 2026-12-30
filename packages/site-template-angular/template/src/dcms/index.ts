/**
 * The DCMS-owned layer of an Angular site, beside `src/api/`.
 *
 * Everything here is generated: the editor's **Refresh API** button re-pulls it from DCMS along
 * with `openapi.json` and the typed client, so a local edit is overwritten. Configure it from your
 * own code instead: `installAnalytics()` takes options, and `<dcms-cookie-consent>` takes inputs.
 */

export {
  installAnalytics,
  sendPageview,
  trackEvent,
  consentState,
  consentNeeded,
  setConsent,
  onAnalyticsChange,
  type AnalyticsOptions,
  type ConsentState,
} from './analytics';

export { CookieConsent } from './cookie-consent';
export { siteAccess, guardSiteRoute, signInIfRequired } from './access-core';
export { siteAccessGuard, siteUser, siteAccessFor } from './access';
