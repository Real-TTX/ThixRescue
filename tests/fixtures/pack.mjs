// Packs the downloaded images tighter before they are committed: gzip -> brotli (a third of the size), the names in expected.json follow.
//   node tests/fixtures/pack.mjs <folder of the artifact> <data | volumes | large | layouts | deleted | zfs | search | crypt | windows | formatted | bitlocker | apfs>      writes tests/fixtures/<set>
// The members of a layout go into one file, one behind the other, and all layouts share one index.json.
import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { fileURLToPath } from 'node:url';

const [source, set = 'data'] = process.argv.slice(2);
const target = path.join(path.dirname(fileURLToPath(import.meta.url)), set);
fs.rmSync(target, { recursive: true, force: true });
fs.mkdirSync(target, { recursive: true });
let total = 0;
const unpack = (name, file) => zlib.gunzipSync(fs.readFileSync(path.join(source, name, file)), { maxOutputLength: 2 ** 31 });
function pack(raw, file) {
  const packed = zlib.brotliCompressSync(raw, { params: { [zlib.constants.BROTLI_PARAM_QUALITY]: 9, [zlib.constants.BROTLI_PARAM_LGWIN]: 24, [zlib.constants.BROTLI_PARAM_SIZE_HINT]: raw.length } });
  fs.writeFileSync(path.join(target, file), packed);
  total += packed.length;
}

const layouts = [];
for (const name of fs.readdirSync(source).sort()) {
  const expected = JSON.parse(fs.readFileSync(path.join(source, name, 'expected.json'), 'utf8'));
  if (set === 'layouts') {
    const members = expected.members.map(member => unpack(name, member.file));
    pack(Buffer.concat(members), `${name}.br`);
    layouts.push({ name, size: Number(expected.reports.size), members: expected.members.map((member, index) => ({ length: members[index].length, ...member.memberships[0] })) });
    continue;
  }

  fs.mkdirSync(path.join(target, name), { recursive: true });
  for (const member of expected.members) {
    const raw = unpack(name, member.file);
    member.file = member.file.replace(/\.gz$/, '.br');
    pack(raw, path.join(name, member.file));
  }

  fs.writeFileSync(path.join(target, name, 'expected.json'), JSON.stringify(expected, null, 2) + '\n');
}

if (layouts.length > 0) {
  fs.writeFileSync(path.join(target, 'index.json'), JSON.stringify(layouts, null, 1) + '\n');
}

console.log(`${(total / 1024 / 1024).toFixed(1)} MB`);
