import type { ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render } from '@testing-library/react';

/** Renders with a fresh query client: no retries, so a failed load shows at once. */
export function renderWithQuery(ui: ReactNode) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
  return { client, ...render(<QueryClientProvider client={client}>{ui}</QueryClientProvider>) };
}

/** A platform operator holding the given permissions, as /me returns one. */
export const me = (...permissions: string[]) => ({
  userId: 'u1', name: 'Op', email: 'op@test', isSuperAdmin: false, roles: [], permissions,
});
