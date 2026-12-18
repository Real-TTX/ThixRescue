// Draws the icon of ThixRescue in the icon system of Matthix.Apps (docs/ICONS.md): palette() and resvg come from there, the motif is here until the app
// is in the catalog. Needs the sibling repository ../Matthix.Apps with its node_modules.   node tools/render-icon.mjs
import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const system = path.resolve(root, '..', 'Matthix.Apps', 'tools', 'icon-system');
const { palette } = await import(pathToFileURL(path.join(system, 'color.mjs')).href);
const { Resvg } = createRequire(path.join(system, 'render.mjs'))('@resvg/resvg-js');

const c = palette('#15803D');
// A hard disk whose platter is a life ring.
const band = (angle) => `<path d="M128 46V88" transform="rotate(${angle} 128 114)" stroke="${c.ink}" stroke-width="30" fill="none"/>`;
const motif = `
  <rect x="50" y="40" width="156" height="176" rx="28" fill="url(#paper)" filter="url(#lift)"/>
  <circle cx="128" cy="114" r="47" fill="none" stroke="${c.ink}" stroke-opacity="0.22" stroke-width="42"/>
  ${[45, 135, 225, 315].map(band).join('\n  ')}
  <path d="M78 198H124" stroke="${c.ink}" stroke-opacity="0.4" stroke-width="12" stroke-linecap="round"/>
  <circle cx="178" cy="198" r="8" fill="${c.ink}"/>`;
const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="256" height="256" viewBox="0 0 256 256">
  <!-- ThixRescue: a hard disk whose platter is a life ring. Icon system of Matthix.Apps, main colour ${c.main}. -->
  <defs>
    <linearGradient id="tile" x1="0" y1="0" x2="0.55" y2="1"><stop offset="0" stop-color="${c.top}"/><stop offset="1" stop-color="${c.bottom}"/></linearGradient>
    <linearGradient id="paper" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#FFFFFF"/><stop offset="1" stop-color="${c.tint}"/></linearGradient>
    <filter id="lift" x="-25%" y="-25%" width="150%" height="160%"><feDropShadow dx="0" dy="6" stdDeviation="7" flood-color="${c.shade}" flood-opacity="0.4"/></filter>
  </defs>
  <rect x="16" y="16" width="224" height="224" rx="52" fill="url(#tile)"/>${motif}
</svg>
`;
fs.writeFileSync(path.join(root, 'branding', 'icon.svg'), svg);
// The glyph of the menu bar: one colour on nothing (a template image on macOS, the system colours it).
const tray = `<svg xmlns="http://www.w3.org/2000/svg" width="256" height="256" viewBox="0 0 256 256">
  <defs><mask id="cut"><rect width="256" height="256" fill="#FFFFFF"/>${[45, 135, 225, 315].map((angle) => `<path d="M128 20V96" transform="rotate(${angle} 128 112)" stroke="#000000" stroke-width="26"/>`).join('')}<circle cx="128" cy="112" r="26" fill="#000000"/></mask></defs>
  <rect x="38" y="10" width="180" height="236" rx="34" fill="none" stroke="#000000" stroke-width="20"/>
  <circle cx="128" cy="112" r="64" fill="#000000" mask="url(#cut)"/>
  <path d="M82 212H134" stroke="#000000" stroke-width="18" stroke-linecap="round"/>
</svg>
`;
fs.writeFileSync(path.join(root, 'branding', 'logo-tray.svg'), tray);

const render = (source, size) => new Resvg(source, { fitTo: { mode: 'width', value: size }, background: 'rgba(0,0,0,0)' }).render().asPng();
const png = (size) => render(svg, size);
// macOS wants Apple's margin around the tile: the drawing at 824/1024
const mac = svg.replace('viewBox="0 0 256 256"', `viewBox="${-((224 * 1024) / 824 - 256) / 2} ${-((224 * 1024) / 824 - 256) / 2} ${(224 * 1024) / 824} ${(224 * 1024) / 824}"`);

function ico(sizes) {
  const images = sizes.map(png);
  const head = Buffer.alloc(6 + 16 * sizes.length);
  head.writeUInt16LE(1, 2);
  head.writeUInt16LE(sizes.length, 4);
  let offset = head.length;
  sizes.forEach((size, i) => {
    const at = 6 + 16 * i;
    head[at] = head[at + 1] = size % 256;
    head.writeUInt16LE(1, at + 4);
    head.writeUInt16LE(32, at + 6);
    head.writeUInt32LE(images[i].length, at + 8);
    head.writeUInt32LE(offset, at + 12);
    offset += images[i].length;
  });
  return Buffer.concat([head, ...images]);
}

const pngs = path.join(root, 'branding', 'png');
const assets = path.join(root, 'src', 'ThixRescue', 'Assets');
fs.mkdirSync(pngs, { recursive: true });
fs.mkdirSync(assets, { recursive: true });
for (const size of [16, 32, 64, 128, 256, 512, 1024]) {
  fs.writeFileSync(path.join(pngs, `thixrescue-${size}.png`), png(size));
  fs.writeFileSync(path.join(pngs, `thixrescue-mac-${size}.png`), render(mac, size));
}

fs.writeFileSync(path.join(assets, 'logo-256.png'), png(256));
fs.writeFileSync(path.join(assets, 'logo-64.png'), png(64));
fs.writeFileSync(path.join(assets, 'thixrescue.ico'), ico([16, 20, 24, 32, 40, 48, 64, 256]));
fs.writeFileSync(path.join(assets, 'tray-windows.ico'), ico([16, 20, 24, 32, 48]));
fs.writeFileSync(path.join(assets, 'tray-macos.png'), render(tray, 44));
for (const name of ['logo-256.png', 'logo-64.png', 'thixrescue.ico']) {
  fs.copyFileSync(path.join(assets, name), path.join(root, 'mockup', 'Assets', name));
}

console.log('branding/icon.svg, branding/logo-tray.svg, branding/png, src/ThixRescue/Assets, mockup/Assets');
