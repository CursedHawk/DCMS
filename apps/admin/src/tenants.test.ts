import { afterEach, describe, expect, it } from 'vitest';
import { adoptTenantFromUrl, getCurrentEnvironment, getCurrentTenantSlug } from './tenants';

describe('adoptTenantFromUrl', () => {
  afterEach(() => {
    localStorage.clear();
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
