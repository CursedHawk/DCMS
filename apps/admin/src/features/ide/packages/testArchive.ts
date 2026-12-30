import { createHash } from 'node:crypto';
import { gzipSync } from 'node:zlib';

/** Archives for tests, here and in e2e: what npm would serve for `files`. */

export interface TarEntry {
  name: string;
  content?: string | Buffer;
  type?: string;
  /** What the header claims, when that is not the content's length. */
  size?: number;
}

export function tar(entries: TarEntry[]): Buffer {
  const blocks = entries.flatMap(({ name, content = '', type = '0', size }) => {
    const body = Buffer.from(content);
    const header = Buffer.alloc(512);
    header.write(name, 0, 100);
    header.write('0000644', 100);
    header.write((size ?? body.length).toString(8).padStart(11, '0'), 124);
    header.write('        ', 148);
    header.write(type, 156);
    header.write('ustar\0' + '00', 257);
    header.write(header.reduce((sum, byte) => sum + byte, 0).toString(8).padStart(6, '0') + '\0 ', 148);
    return [header, body, Buffer.alloc((512 - (body.length % 512)) % 512)];
  });
  return gzipSync(Buffer.concat([...blocks, Buffer.alloc(1024)]));
}

export const integrityOf = (archive: Buffer) => `sha512-${createHash('sha512').update(archive).digest('base64')}`;

export function npmPackage(name: string, version: string, files: Record<string, string>) {
  const archive = tar(Object.entries(files).map(([path, content]) => ({ name: `package/${path}`, content })));
  const resolved = `https://registry.npmjs.org/${name}/-/${name.split('/').at(-1)}-${version}.tgz`;
  return { archive, installed: { path: `node_modules/${name}`, name, version, resolved, integrity: integrityOf(archive) } };
}
