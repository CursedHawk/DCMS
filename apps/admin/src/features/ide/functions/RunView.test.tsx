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
const t = (key: string, vars?: Record<string, unknown>) => {
  const told = Object.entries(vars ?? {}).filter(([k]) => k !== 'defaultValue');
  return told.length ? `${key} ${JSON.stringify(Object.fromEntries(told))}` : key;
};
const translation = { t, i18n: { language: 'en' } };
vi.mock('react-i18next', () => ({ useTranslation: () => translation }));

const spec = (name: string, file: string, runtime = 'node'): FunctionSpec => ({
  name, file, runtime, triggers: [], http: [], uses: { tables: {}, contracts: [], egress: [], secrets: [], emits: [] },
});
const specs = [spec('orders/total', 'functions/Orders/Orders.cs', 'dotnet'), spec('orders/refund', 'functions/Orders/Orders.cs', 'dotnet'), spec('hello', 'functions/hello.ts')];
const failed = { id: 'r1', function: 'orders/refund', deployment: 3, trigger: 'http', status: 'Failed', attempts: 1, error: 'boom', durationMs: 12, createdAt: '2026-12-07T10:00:00Z', runBy: 'ada@example.com' };
const tested = { ...failed, id: 'r2', deployment: 0, trigger: 'test', status: 'Succeeded', error: null, runBy: null };

function renderRun() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={client}>
      <RunView functionsApi="/api/admin/plugins/fns" />
    </QueryClientProvider>,
  );
}

const choices = () => within(screen.getByLabelText('ide.run.function')).getAllByRole('option').map((o) => o.textContent);
/** A row's text, not the filter's option of the same name. */
const cells = (text: string) => screen.getAllByText(text).filter((e) => e.tagName !== 'OPTION');
const asked = () => vi.mocked(api.get).mock.calls.map(([path]) => path as string).filter((p) => p.includes('/runs?'));

describe('RunView', () => {
  beforeEach(() => {
    toast.success.mockReset();
    vi.mocked(api.post).mockReset().mockImplementation((path: string) =>
      Promise.resolve(path.endsWith('/check') ? { ok: true, specs } : { status: 'ok', result: { done: true }, logs: '', calls: 0, durationMs: 3 }));
    vi.mocked(api.get).mockReset().mockImplementation((path: string) =>
      Promise.resolve(path.endsWith('/runs/r1')
        ? { run: failed, input: { orderId: 7 }, trigger: { simulated: 'http', test: true }, result: null, logs: 'log line', calls: 0, trace: [] }
        : { items: path.includes('function=orders%2Frefund') ? [failed, tested] : [], more: false }));
    useVfs.setState({ files: {}, activePath: 'functions/Orders/Orders.cs' });
  });

  it('lists only the open file’s functions, follows the editor, and can list them all', async () => {
    renderRun();
    await waitFor(() => expect(choices()).toEqual(['orders/total (C#)', 'orders/refund (C#)']));
    expect(screen.getByLabelText('ide.run.function')).toHaveValue('orders/total');
    await waitFor(() => expect(asked()).toContain('/api/admin/plugins/fns/runs?page=1&function=orders%2Ftotal'));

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

  it('tables the function’s runs, a test of the draft marked as one; a row opens and replays into the form', async () => {
    renderRun();
    await waitFor(() => expect(choices()).toHaveLength(2));
    expect(await screen.findByText('ide.run.historyEmpty')).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText('ide.run.function'), { target: { value: 'orders/refund' } });
    // Deployment 0 and "IDE test": the draft's test, as the table shows it (the filter's option aside).
    expect((await screen.findAllByText('ide.runsTable.draft')).length).toBeGreaterThan(0);
    expect(cells('ide.runsTable.triggers.test').length).toBeGreaterThan(0);
    // Who ran each: the member's email; a run nobody ran by hand says so.
    expect(screen.getAllByText('ada@example.com').length).toBeGreaterThan(0);
    expect(screen.getAllByText('ide.runsTable.automatic').length).toBeGreaterThan(0);

    fireEvent.click(cells('ide.runsTable.statuses.Failed')[0]);
    expect(await screen.findByText('log line')).toBeInTheDocument();
    expect(screen.getByText('boom')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'ide.runs.replay' }));
    expect(screen.getByLabelText('ide.run.input')).toHaveValue(JSON.stringify({ orderId: 7 }, null, 2));
    expect(screen.getByLabelText('ide.run.trigger')).toHaveValue('http');
    expect(screen.getByLabelText('ide.run.function')).toHaveValue('orders/refund');
    expect(toast.success).toHaveBeenCalledWith('ide.run.replayLoaded');

    fireEvent.click(screen.getByRole('button', { name: 'ide.run.backToRuns' }));
    expect(cells('ide.runsTable.statuses.Failed').length).toBeGreaterThan(0);
  });

  it('searches by text, what started it, when and how slow, across every function on request', async () => {
    renderRun();
    await waitFor(() => expect(choices()).toHaveLength(2));
    fireEvent.change(screen.getByLabelText('ide.runsTable.text'), { target: { value: 'kaput' } });
    fireEvent.change(screen.getByLabelText('ide.runsTable.trigger'), { target: { value: 'test' } });
    fireEvent.change(screen.getByLabelText('ide.runsTable.minMs'), { target: { value: '250' } });
    fireEvent.change(screen.getByLabelText('ide.runsTable.runBy'), { target: { value: 'ada' } });
    fireEvent.change(screen.getByLabelText('ide.runsTable.from'), { target: { value: '2026-12-01T08:00' } });
    await waitFor(() => expect(asked().at(-1)).toBe('/api/admin/plugins/fns/runs?page=1&function=orders%2Ftotal&text=kaput&trigger=test&runBy=ada'
      + `&from=${encodeURIComponent(new Date('2026-12-01T08:00').toISOString())}&minMs=250`));

    fireEvent.click(screen.getByLabelText('ide.run.onlySelected {"fn":"orders/total"}'));
    await waitFor(() => expect(asked().at(-1)).not.toContain('function='));
    // Five filters narrow it, besides the search: one click clears them.
    fireEvent.click(screen.getByRole('button', { name: /ide\.runsTable\.clear/ }));
    await waitFor(() => expect(asked().at(-1)).toBe('/api/admin/plugins/fns/runs?page=1'));
  });

  it('shows a run’s result once it ran, and the history again on request', async () => {
    renderRun();
    await waitFor(() => expect(choices()).toHaveLength(2));
    fireEvent.click(screen.getByRole('button', { name: 'ide.run.run' }));
    expect(await screen.findByTestId('run-outcome')).toBeInTheDocument();
    expect(api.post).toHaveBeenCalledWith('/api/admin/plugins/fns/test', expect.objectContaining({ function: 'orders/total' }));
    fireEvent.click(screen.getByRole('tab', { name: 'ide.run.panes.runs' }));
    expect(screen.getByLabelText('ide.runsTable.text')).toBeInTheDocument();
  });
});
