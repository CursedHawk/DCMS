import { afterEach, describe, expect, it } from 'vitest';
import { adoptTenantFromUrl, getCurrentEnvironment, getCurrentTenantSlug, sameOriginPath } from './tenants';

describe('adoptTenantFromUrl', () => {
  afterEach(() => {
    localStorage.clear();
    sessionStorage.clear();
    window.history.replaceState({}, '', '/');
  });

  it('adopts the tenant and the environment the platform console names, then drops them from the URL', () => {
    window.history.replaceState({}, '', '/media?tenant=acme&environment=staging');
    adoptTenantFromUrl();
    expect(getCurrentTenantSlug()).toBe('acme');
    expect(getCurrentEnvironment()).toBe('staging');
    expect(window.location.search).toBe('');
  });

  it('treats production as no environment', () => {
    localStorage.setItem('dcms.environment:acme', 'staging');
    window.history.replaceState({}, '', '/media?tenant=acme&environment=production');
    adoptTenantFromUrl();
    expect(getCurrentEnvironment()).toBeNull();
  });

  it('leaves the stored environment alone when none is named', () => {
    localStorage.setItem('dcms.environment:acme', 'staging');
    window.history.replaceState({}, '', '/media?tenant=acme');
    adoptTenantFromUrl();
    expect(getCurrentEnvironment()).toBe('staging');
  });
});

describe('getCurrentEnvironment', () => {
  afterEach(() => {
    localStorage.clear();
    sessionStorage.clear();
  });

  it('keeps this tab in its environment when another tab switches', () => {
    localStorage.setItem('dcms.tenant', 'acme');
    localStorage.setItem('dcms.environment:acme', 'staging');
    expect(getCurrentEnvironment()).toBe('staging');
    // Another tab picks development: shared storage changes, this tab's own does not.
    localStorage.setItem('dcms.environment:acme', 'development');
    expect(getCurrentEnvironment()).toBe('staging');
  });

  it('keeps this tab in its workspace when another tab switches', () => {
    localStorage.setItem('dcms.tenant', 'acme');
    expect(getCurrentTenantSlug()).toBe('acme');
    localStorage.setItem('dcms.tenant', 'globex');
    expect(getCurrentTenantSlug()).toBe('acme');
    // A tab opened now starts in the workspace chosen last.
    sessionStorage.clear();
    expect(getCurrentTenantSlug()).toBe('globex');
  });

  it('keeps a tab in production when another tab leaves it', () => {
    localStorage.setItem('dcms.tenant', 'acme');
    expect(getCurrentEnvironment()).toBeNull();
    localStorage.setItem('dcms.environment:acme', 'development');
    expect(getCurrentEnvironment()).toBeNull();
  });
});

describe('sameOriginPath', () => {
  const origin = 'https://admin.example.test';
  it('keeps a path of this console, with its query', () => {
    expect(sameOriginPath('/content?instance=a&type=b', origin)).toBe('/content?instance=a&type=b');
  });
  it('refuses anything that leaves it', () => {
    for (const to of ['//evil.test/x', '/\\evil.test/x', 'https://evil.test/', 'javascript:alert(1)', '\t//evil.test']) {
      expect(sameOriginPath(to, origin), to).toBeNull();
    }
  });
});
