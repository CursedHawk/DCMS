/** Runtime configuration. */
export const config = {
  /**
   * Leave empty on a site DCMS builds and hosts: it is served from the tenant's own domain, which
   * answers /api same-origin. Set it only for local development against a remote tenant.
   */
  apiBaseUrl: '',
};
