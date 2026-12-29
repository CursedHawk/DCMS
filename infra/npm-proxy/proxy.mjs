// The one way out of a site build's install step (ADR 0051): an HTTP CONNECT proxy that opens
// tunnels to the npm registries and to nothing else. The install container sits on an internal
// network whose only other member is this, so a manifest or lockfile naming any other address
// (an internal service, a metadata endpoint, a git host) cannot reach it.
import { createServer } from 'node:http';
import { connect } from 'node:net';
import { pathToFileURL } from 'node:url';

export const ALLOWED = new Set(['registry.npmjs.org:443', 'registry.yarnpkg.com:443', 'repo.yarnpkg.com:443']);

const IDLE_MS = 120_000;

/** @param open how a tunnel is opened; tests replace it. */
export function createProxy(open = (host, port) => connect(port, host)) {
  // Plain requests are never forwarded: 200 for the health check, 403 for anything else.
  const server = createServer((req, res) => res.writeHead(req.url === '/health' ? 200 : 403).end());
  server.on('connect', (req, client, head) => {
    client.on('error', () => client.destroy());
    if (!ALLOWED.has(req.url)) {
      console.log(`refused ${JSON.stringify(req.url.slice(0, 200))}`);
      client.end('HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n');
      return;
    }
    const [host, port] = req.url.split(':');
    const upstream = open(host, Number(port));
    let tunnelled = false;
    upstream.on('connect', () => {
      tunnelled = true;
      client.write('HTTP/1.1 200 Connection Established\r\n\r\n');
      if (head.length > 0) upstream.write(head);
      upstream.pipe(client).pipe(upstream);
    });
    upstream.on('error', () => (tunnelled ? client.destroy() : client.end('HTTP/1.1 502 Bad Gateway\r\n\r\n')));
    // end, not destroy: what the registry sent last may still be on its way to the client.
    upstream.on('close', () => client.end());
    client.on('close', () => upstream.destroy());
    client.setTimeout(IDLE_MS, () => client.destroy());
  });
  return server;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  createProxy().listen(8888, '0.0.0.0', () => console.log('npm-proxy listening on 8888'));
  // PID 1 has no default handler: without this a stop waits for the kill.
  process.on('SIGTERM', () => process.exit(0));
}
