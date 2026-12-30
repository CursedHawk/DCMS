import { Component, DestroyRef, inject, input, signal } from '@angular/core';
import { consentNeeded, gaMeasurementId, onAnalyticsChange, setConsent } from './analytics';

/**
 * The cookie notice.
 *
 * Renders nothing at all unless there is something to consent to: the tenant records analytics or
 * the site reports to Google Analytics, and this visitor has not already answered.
 *
 * The styles are deliberately plain, and every class is `dcms-consent*`. Restyle it from the site's
 * own stylesheet with a more specific rule (`dcms-cookie-consent .dcms-consent`), or through
 * `--dcms-consent-bg` and `--dcms-consent-fg`: "Refresh API" overwrites this file.
 */
@Component({
  selector: 'dcms-cookie-consent',
  template: `
    @if (visible()) {
      <div class="dcms-consent" role="dialog" aria-live="polite" aria-label="Cookie notice">
        <p class="dcms-consent-text">
          {{ message() ?? (google() ? withGoogle : anonymous) }}
          @if (policyUrl(); as url) {
            <a [href]="url">{{ policyLabel() }}</a>
          }
        </p>
        <!-- Decline first, so it is the first focus target: an accept button that catches a stray
             Enter is not consent. -->
        <div class="dcms-consent-actions">
          <button type="button" class="dcms-consent-decline" (click)="answer('denied')">{{ declineLabel() }}</button>
          <button type="button" class="dcms-consent-accept" (click)="answer('granted')">{{ acceptLabel() }}</button>
        </div>
      </div>
    }
  `,
  styles: `
    .dcms-consent {
      position: fixed;
      left: 1rem;
      right: 1rem;
      bottom: 1rem;
      z-index: 2147483000;
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 0.75rem 1rem;
      max-width: 44rem;
      margin: 0 auto;
      padding: 0.875rem 1rem;
      border-radius: 0.5rem;
      background: var(--dcms-consent-bg, #111);
      color: var(--dcms-consent-fg, #fff);
      box-shadow: 0 8px 30px rgba(0, 0, 0, 0.25);
      font: 400 0.875rem/1.5 system-ui, sans-serif;
    }
    .dcms-consent-text {
      margin: 0;
      flex: 1 1 16rem;
    }
    a {
      color: inherit;
      text-underline-offset: 2px;
    }
    .dcms-consent-actions {
      display: flex;
      gap: 0.5rem;
      margin-left: auto;
    }
    button {
      cursor: pointer;
      border-radius: 0.375rem;
      padding: 0.4rem 0.9rem;
      font: inherit;
      font-weight: 600;
      border: 1px solid currentColor;
      background: transparent;
      color: inherit;
    }
    .dcms-consent-accept {
      background: var(--dcms-consent-fg, #fff);
      color: var(--dcms-consent-bg, #111);
      border-color: transparent;
    }
  `,
})
export class CookieConsent {
  /** Replaces the default explanation. Keep it honest and specific. */
  readonly message = input<string>();
  readonly acceptLabel = input('Accept');
  readonly declineLabel = input('Decline');
  /** Link to the site's own privacy/cookie policy. */
  readonly policyUrl = input<string>();
  readonly policyLabel = input('Privacy policy');

  protected readonly withGoogle =
    'We use analytics, including Google Analytics, to understand how this site is used. Nothing is stored or sent until you accept.';
  protected readonly anonymous =
    'We use anonymous analytics to understand how this site is used. No data is stored until you accept.';
  protected readonly visible = signal(false);
  /** Google Analytics can turn up after the banner is already shown, and the text has to follow. */
  protected readonly google = signal(false);
  protected readonly answer = setConsent;

  constructor() {
    const sync = () => {
      this.visible.set(consentNeeded());
      this.google.set(gaMeasurementId() !== null);
    };
    sync();
    inject(DestroyRef).onDestroy(onAnalyticsChange(sync));
  }
}
