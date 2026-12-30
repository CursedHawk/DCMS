import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { extname, join } from 'node:path';

const APP = join(import.meta.dirname, '../../apps/site-runner');
const TYPES: Record<string, string> = { '.html': 'text/html', '.js': 'text/javascript', '.bin': 'application/octet-stream' };

/** The preview runner at an origin of its own, with the headers site-host gives it (SiteRunner.cs). */
export async function serveRunner(): Promise<{ url: string; close: () => void }> {
  if (!existsSync(join(APP, 'dist/index.html'))) execFileSync('pnpm', ['--filter', '@dcms/site-runner', 'build'], { stdio: 'inherit' });
  const server: Server = createServer((request, response) => {
    const path = new URL(request.url ?? '/', 'http://runner').pathname;
    const file = join(APP, 'dist', path === '/' ? 'index.html' : path);
    const found = file.startsWith(join(APP, 'dist')) && existsSync(file);
    response.writeHead(found ? 200 : 404, {
      'content-type': TYPES[extname(file)] ?? 'text/plain',
      'content-security-policy':
        "frame-ancestors http://127.0.0.1:5173; default-src 'self'; script-src 'self' 'unsafe-eval' 'wasm-unsafe-eval' blob:; worker-src 'self' blob:; style-src 'self' 'unsafe-inline'; frame-src 'self'; connect-src 'self' data: https://registry.npmjs.org",
      'cross-origin-embedder-policy': 'require-corp',
      'cross-origin-resource-policy': 'cross-origin',
      'service-worker-allowed': '/',
    });
    response.end(found ? readFileSync(file) : 'Not found');
  });
  await new Promise<void>((resolve) => server.listen(0, 'localhost', resolve));
  return { url: `http://localhost:${(server.address() as AddressInfo).port}`, close: () => server.close() };
}
