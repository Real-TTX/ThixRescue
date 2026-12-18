// Packs the downloaded images tighter before they are committed: gzip -> brotli (a third of the size), the names in expected.json follow.
//   node tests/fixtures/pack.mjs <folder of the artifact>      writes tests/fixtures/data
import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { fileURLToPath } from 'node:url';

const source = process.argv[2];
const target = path.join(path.dirname(fileURLToPath(import.meta.url)), 'data');
fs.rmSync(target, { recursive: true, force: true });
let total = 0;
for (const name of fs.readdirSync(source).sort()) {
  const expected = JSON.parse(fs.readFileSync(path.join(source, name, 'expected.json'), 'utf8'));
  fs.mkdirSync(path.join(target, name), { recursive: true });
  for (const member of expected.members) {
    const raw = zlib.gunzipSync(fs.readFileSync(path.join(source, name, member.file)));
    member.file = member.file.replace(/\.gz$/, '.br');
    const packed = zlib.brotliCompressSync(raw, { params: { [zlib.constants.BROTLI_PARAM_QUALITY]: 9, [zlib.constants.BROTLI_PARAM_LGWIN]: 24, [zlib.constants.BROTLI_PARAM_SIZE_HINT]: raw.length } });
    fs.writeFileSync(path.join(target, name, member.file), packed);
    total += packed.length;
  }

  fs.writeFileSync(path.join(target, name, 'expected.json'), JSON.stringify(expected, null, 2) + '\n');
}

console.log(`${(total / 1024 / 1024).toFixed(1)} MB`);
