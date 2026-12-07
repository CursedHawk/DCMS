import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { api } from '../../../lib/api';
import { useVfs } from '../../site-source/vfs';
import type { FunctionSpec } from './FunctionsView';
import { RunView } from './RunView';

const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock('sonner', () => ({ toast }));
// The barrel loads Monaco; the store alone is what the Run tab reads.
vi.mock('../../site-source', async () => ({ useVfs: (await import('../../site-source/vfs')).useVfs }));
vi.mock('../../../lib/api', async (original) => ({
  ...(await original<typeof import('../../../lib/api')>()),
  api: { get: vi.fn(), post: vi.fn() },
}));
// Stable, as the real ones are: the key, and what it was told, is what a test reads.
const t = (key: string, vars?: Record<string, unknown>) => (vars ? `${key} ${JSON.stringify(vars)}` : key);
const translation = { t, i18n: { language: 'en' } };
vi.mock('react-i18next', () => ({ useTranslation: () => translation }));

const spec = (name: string, file: string, runtime = 'node'): FunctionSpec => ({
  name, file, runtime, triggers: [], http: [], uses: { tables: {}, contracts: [], egress: [], secrets: [], emits: [] },
});
const specs = [spec('orders/total', 'functions/Orders/Orders.cs', 'dotnet'), spec('orders/refund', 'functions/Orders/Orders.cs', 'dotnet'), spec('hello', 'functions/hello.ts')];
const run = { id: 'r1', function: 'orders/refund', deployment: 3, trigger: 'http', status: 'Failed', attempts: 1, error: 'boom', durationMs: 12, createdAt: '2026-12-07T10:00:00Z' };

function renderRun() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={client}>
      <RunView functionsApi="/api/admin/plugins/fns" />
    </QueryClientProvider>,
  );
}

const choices = () => within(screen.getByLabelText('ide.run.function')).getAllByRole('option').map((o) => o.textContent);

describe('RunView', () => {
  beforeEach(() => {
    toast.success.mockReset();
    vi.mocked(api.post).mockReset().mockResolvedValue({ ok: true, specs });
    vi.mocked(api.get).mockReset().mockImplementation((path: string) =>
      Promise.resolve(path.endsWith('/runs/r1')
        ? { run, input: { orderId: 7 }, result: null, logs: 'log line', calls: 0, trace: [] }
        : { items: path.includes('function=orders%2Frefund') ? [run] : [], more: false }));
    useVfs.setState({ files: {}, activePath: 'functions/Orders/Orders.cs' });
  });

  it('lists only the open file’s functions, follows the editor, and can list them all', async () => {
    renderRun();
    await waitFor(() => expect(choices()).toEqual(['orders/total (C#)', 'orders/refund (C#)']));
    expect(screen.getByLabelText('ide.run.function')).toHaveValue('orders/total');
    expect(api.get).toHaveBeenCalledWith('/api/admin/plugins/fns/runs?page=1&function=orders%2Ftotal');

    act(() => useVfs.setState({ activePath: 'functions/hello.ts' }));
    await waitFor(() => expect(screen.getByLabelText('ide.run.function')).toHaveValue('hello'));
    expect(choices()).toEqual(['hello (TS)']);

    fireEvent.click(screen.getByRole('button', { name: 'ide.run.showAll' }));
    expect(choices()).toHaveLength(3);

    // A file that is not a function keeps whatever was picked.
    fireEvent.change(screen.getByLabelText('ide.run.function'), { target: { value: 'orders/refund' } });
    act(() => useVfs.setState({ activePath: 'README.md' }));
    expect(screen.getByLabelText('ide.run.function')).toHaveValue('orders/refund');
  });

  it('shows the picked function’s runs; one opens in full and replays its input into the form', async () => {
    renderRun();
    await waitFor(() => expect(choices()).toHaveLength(2));
    expect(await screen.findByText('ide.run.historyEmpty')).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText('ide.run.function'), { target: { value: 'orders/refund' } });
    fireEvent.click(await within(screen.getByTestId('run-history')).findByRole('button', { name: /Failed/ }));
    expect(await screen.findByText('log line')).toBeInTheDocument();
    expect(screen.getByText('boom')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'ide.runs.replay' }));
    expect(screen.getByLabelText('ide.run.input')).toHaveValue(JSON.stringify({ orderId: 7 }, null, 2));
    expect(screen.getByLabelText('ide.run.trigger')).toHaveValue('http');
    expect(screen.getByLabelText('ide.run.function')).toHaveValue('orders/refund');
    expect(toast.success).toHaveBeenCalledWith('ide.run.replayLoaded');
  });
});
