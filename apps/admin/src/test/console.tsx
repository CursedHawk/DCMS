import { QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, Outlet, RouterProvider } from '@tanstack/react-router';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { ConfirmProvider, PermissionProvider, TourProvider } from '@dcms/ui';
import { queryClient } from '../lib/queryClient';

window.scrollTo = () => {};

/** A console page at `url`, in a real router, for someone who may do everything. */
export function renderPage(url: string, routes: Record<string, () => React.ReactNode>) {
  queryClient.clear();
  queryClient.setDefaultOptions({ queries: { retry: false } });
  const root = createRootRoute({ component: Outlet });
  const tree = root.addChildren(Object.entries(routes).map(([path, component]) => createRoute({ getParentRoute: () => root, path, component })));
  const router = createRouter({ routeTree: tree, history: createMemoryHistory({ initialEntries: [url] }) });
  render(
    <QueryClientProvider client={queryClient}>
      <PermissionProvider value={{ isSuperAdmin: true, permissions: [] } as never}>
        <ConfirmProvider>
          <TourProvider>
            <RouterProvider router={router as never} />
          </TourProvider>
        </ConfirmProvider>
      </PermissionProvider>
    </QueryClientProvider>,
  );
  return router;
}

/** Chooses `option` in the select labelled `label`; the test file mocks in `nativeSelect`. */
export async function pick(label: string, option: string | RegExp) {
  const select = await screen.findByLabelText(label);
  const found = (await within(select).findByRole('option', { name: option })) as HTMLOptionElement;
  fireEvent.change(select, { target: { value: found.value } });
}

export const type = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });
export const press = async (name: string | RegExp) => fireEvent.click(await screen.findByRole('button', { name }));
