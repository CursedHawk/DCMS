import assert from 'node:assert/strict';
import { once } from 'node:events';
import { request } from 'node:http';
import { connect, createServer } from 'node:net';
import { after, before, test } from 'node:test';
import { createProxy } from './proxy.mjs';

const opened = [];
let echo;
let proxy;

before(async () => {
  echo = createServer((s) => s.pipe(s)).listen(0, '127.0.0.1');
  await once(echo, 'listening');
  proxy = createProxy((host, port) => {
    opened.push(`${host}:${port}`);
    return connect(echo.address().port, '127.0.0.1');
  }).listen(0, '127.0.0.1');
  await once(proxy, 'listening');
});
after(() => {
  proxy.close();
  echo.close();
});

const tunnel = (target) =>
  new Promise((resolve, reject) => {
    const req = request({ port: proxy.address().port, host: '127.0.0.1', method: 'CONNECT', path: target });
    req.on('connect', (res, socket) => resolve({ status: res.statusCode, socket }));
    req.on('error', reject);
    req.end();
  });

test('tunnels to a registry, bytes both ways', async () => {
  const { status, socket } = await tunnel('registry.npmjs.org:443');
  assert.equal(status, 200);
  socket.write('hello');
  const [data] = await once(socket, 'data');
  assert.equal(String(data), 'hello');
  socket.destroy();
  assert.deepEqual(opened, ['registry.npmjs.org:443']);
});

test('a registry that closes first loses nothing', async () => {
  const big = Buffer.alloc(20_000_000, 7);
  const sender = createServer((s) => s.end(big)).listen(0, '127.0.0.1');
  await once(sender, 'listening');
  const direct = createProxy(() => connect(sender.address().port, '127.0.0.1')).listen(0, '127.0.0.1');
  await once(direct, 'listening');
  const req = request({ port: direct.address().port, host: '127.0.0.1', method: 'CONNECT', path: 'registry.npmjs.org:443' }).end();
  const [, socket, head] = await once(req, 'connect');
  let received = head.length;
  for await (const chunk of socket) received += chunk.length;
  assert.equal(received, big.length);
  sender.close();
  direct.close();
});

test('refuses every other target without connecting', async () => {
  const before = opened.length;
  for (const target of [
    'example.com:443', 'registry.npmjs.org:80', 'registry.npmjs.org:22', '169.254.169.254:80', '10.0.0.1:443',
    'postgres:5432', 'registry.npmjs.org.evil.example:443', 'evil@registry.npmjs.org:443', '[::1]:443',
  ]) {
    const { status, socket } = await tunnel(target);
    assert.equal(status, 403, target);
    socket.destroy();
  }
  assert.equal(opened.length, before);
});

test('never forwards a plain request', async () => {
  const get = async (path) => {
    const req = request({ port: proxy.address().port, host: '127.0.0.1', path }).end();
    const [res] = await once(req, 'response');
    res.resume();
    return res.statusCode;
  };
  assert.equal(await get('http://vault:8200/v1/sys/health'), 403);
  assert.equal(await get('/health'), 200);
});
