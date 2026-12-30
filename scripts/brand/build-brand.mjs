// Draws every logo file of the project from one mark, so a different concept or name is one command away:
//   node scripts/brand/build-brand.mjs --mark r-ramp --name RolloutBay
// Needs Node.js and Microsoft Edge; no packages. Does not touch the network.
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const arg = (name, fallback) => { const i = process.argv.indexOf(`--${name}`); return i > 0 ? process.argv[i + 1] : fallback; };
const repo = resolve(dirname(fileURLToPath(import.meta.url)), '../..');
const out = join(repo, 'assets/brand');
const name = arg('name', 'RolloutBay');
const chosen = arg('mark', 'r-ramp');
const edge = arg('edge', 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe');

const blue = '#1D4ED8', amber = '#FFB020', ink = '#0F172A', paper = '#F8FAFC';

// Each mark uses a 24 x 24 grid. "line" is the frame, "cargo" is the thing being delivered.
const marks = {
  'bay-door': [
    { part: 'line', path: 'M4.5,21 V8.5 A5,5 0 0 1 9.5,3.5 H14.5 A5,5 0 0 1 19.5,8.5 V21', stroke: 3 },
    { part: 'line', rect: [8.25, 7.75, 7.5, 2.5], radius: 1.25 },
    { part: 'cargo', rect: [8, 13.5, 8, 9], radius: 1.6 }],
  'r-dock': [
    { part: 'line', path: 'M3,3 H10 A5.5,5.5 0 0 1 12.1,13.6 L19.5,21 H14.5 L7.5,14 H6.5 V21 H3 Z M6.5,6.25 V10.75 H10 A2.25,2.25 0 0 0 10,6.25 Z' },
    { part: 'cargo', rect: [16.3, 10, 5.2, 5.2], radius: 1.2 }],
  'tiles-dock': [
    { part: 'line', path: 'M3.5,8 V18 A3,3 0 0 0 6.5,21 H17.5 A3,3 0 0 0 20.5,18 V8', stroke: 2.6 },
    { part: 'line', rect: [6.9, 11.9, 4.7, 4.7], radius: 1 },
    { part: 'line', rect: [12.4, 11.9, 4.7, 4.7], radius: 1 },
    { part: 'cargo', rect: [9.65, 3.2, 4.7, 4.7], radius: 1 }],
  'arc-bay': [
    { part: 'line', path: 'M20.25,13.5 A8.4,8.4 0 1 1 10.5,3.75', stroke: 3.2 },
    { part: 'line', rect: [8.25, 8.75, 7, 7], radius: 1.6 },
    { part: 'cargo', rect: [16, 3, 5, 5], radius: 1.2 }],

  // Five readings of r-dock: always an R in the frame colour and one square package.
  'r-ramp': [
    { part: 'line', path: 'M3,3 H13.25 A5.75,5.75 0 0 1 13.25,14.5 H12 L14.5,17 V21 L8,14.5 H7 V21 H3 Z M7,6.75 V10.75 H13 A2,2 0 0 0 13,6.75 Z' },
    { part: 'cargo', rect: [15.6, 15.6, 5.6, 5.6], radius: 1.2 }],
  'r-hold': [
    { part: 'line', path: 'M3,3 H13.9 A6.6,6.6 0 0 1 15.6,15.98 L20.6,21 H16.6 L11.8,16.2 H5.8 V21 H3 Z M5.8,5.8 V13.4 H13.9 A3.8,3.8 0 0 0 13.9,5.8 Z' },
    { part: 'cargo', rect: [7, 7, 5.2, 5.2], radius: 1.1 }],
  'r-blocks': [
    { part: 'line', rect: [3, 3, 8.3, 8.3], radius: 1.2 },
    { part: 'line', path: 'M12.7,3 H16.85 A4.15,4.15 0 0 1 16.85,11.3 H12.7 Z' },
    { part: 'line', path: 'M12.7,12.7 L21,21 H13.9 A1.2,1.2 0 0 1 12.7,19.8 Z' },
    { part: 'cargo', rect: [3, 12.7, 8.3, 8.3], radius: 1.2 }],
  'r-door': [
    { part: 'line', path: 'M4.65,19.35 V4.65 H13 A3.7,3.7 0 0 1 13,12.05 H4.65 M13,12.05 C16.6,12.05 19.35,14.4 19.35,17.4 V19.35', stroke: 3.3 },
    { part: 'cargo', rect: [9.1, 15.2, 5.8, 5.8], radius: 1.2 }],
  'r-cut': [
    { part: 'line', path: 'M3,3 H10.75 A5.5,5.5 0 0 1 10.75,14 H3 Z M7,6.6 V10.4 H10.5 A1.9,1.9 0 0 0 10.5,6.6 Z' },
    { part: 'line', path: 'M3,16 H7 V21 H3 Z' },
    { part: 'line', path: 'M8.5,16 H13.5 L18.5,21 H13.5 Z' },
    { part: 'cargo', rect: [16.3, 12.5, 4.9, 4.9], radius: 1 }]
};
const family = ['r-dock', 'r-ramp', 'r-hold', 'r-blocks', 'r-door', 'r-cut'];
const draw = (mark, line, cargo) => marks[mark].map(s => {
  const color = s.part === 'line' ? line : cargo;
  if (s.rect) return `<rect x="${s.rect[0]}" y="${s.rect[1]}" width="${s.rect[2]}" height="${s.rect[3]}" rx="${s.radius}" fill="${color}"/>`;
  return s.stroke ? `<path d="${s.path}" fill="none" stroke="${color}" stroke-width="${s.stroke}" stroke-linecap="round"/>` : `<path d="${s.path}" fill="${color}" fill-rule="evenodd"/>`;
}).join('');
const place = (mark, small) => { const scale = small ? 0.8 : 0.66; return { scale, x: 12 * (1 - scale), y: 12 * (1 - scale) - (mark === 'bay-door' ? 0.35 : 0) }; };

const svg = (w, h, body, title = name, box = `0 0 ${w} ${h}`) =>
  `<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="${h}" viewBox="${box}" role="img" aria-label="${title}"><title>${title}</title>${body}</svg>\n`;
// The app tile: small sizes get a larger mark, because the margin costs too many pixels there.
const tile = (mark, small = false) => {
  const at = place(mark, small);
  return `<rect width="24" height="24" rx="5.4" fill="${blue}"/><g transform="translate(${at.x.toFixed(2)} ${at.y.toFixed(2)}) scale(${at.scale})">${draw(mark, '#FFFFFF', amber)}</g>`;
};
// The same tile for the window of the application (WPF).
const xaml = mark => {
  const at = place(mark, true);
  const shapes = marks[mark].map(s => {
    const color = s.part === 'line' ? '#FFFFFF' : amber;
    const geometry = s.rect ? `<GeometryDrawing.Geometry><RectangleGeometry Rect="${s.rect}" RadiusX="${s.radius}" RadiusY="${s.radius}" /></GeometryDrawing.Geometry>` : '';
    if (s.rect) return `            <GeometryDrawing Brush="${color}">${geometry}</GeometryDrawing>`;
    return s.stroke
      ? `            <GeometryDrawing Geometry="${s.path}"><GeometryDrawing.Pen><Pen Brush="${color}" Thickness="${s.stroke}" StartLineCap="Round" EndLineCap="Round" /></GeometryDrawing.Pen></GeometryDrawing>`
      : `            <GeometryDrawing Brush="${color}" Geometry="F0 ${s.path}" />`;
  }).join('\n');
  return `<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
    <!-- Written by scripts/brand/build-brand.mjs. Do not edit by hand. -->
    <DrawingImage x:Key="BrandTileImage">
        <DrawingImage.Drawing>
            <DrawingGroup>
                <GeometryDrawing Brush="${blue}"><GeometryDrawing.Geometry><RectangleGeometry Rect="0,0,24,24" RadiusX="5.4" RadiusY="5.4" /></GeometryDrawing.Geometry></GeometryDrawing>
                <DrawingGroup Transform="${at.scale} 0 0 ${at.scale} ${at.x.toFixed(2)} ${at.y.toFixed(2)}">
${shapes}
                </DrawingGroup>
            </DrawingGroup>
        </DrawingImage.Drawing>
    </DrawingImage>
</ResourceDictionary>
`;
};
const word = (fill, x, y, size) => `<text x="${x}" y="${y}" font-family="'Segoe UI Variable Display','Segoe UI',system-ui,sans-serif" font-size="${size}" font-weight="600" letter-spacing="${-size * 0.02}" fill="${fill}">${name}</text>`;

const work = mkdtempSync(join(tmpdir(), 'rb-brand-'));
function render(html, width, height, file) {
  const page = join(work, 'page.html');
  writeFileSync(page, `<!doctype html><meta charset="utf-8"><style>html,body{margin:0;background:transparent;overflow:hidden}svg{display:block}</style>${html}`);
  // Edge refuses very small windows, so the picture is cut from a larger one by the page itself.
  execFileSync(edge, ['--headless=new', '--disable-gpu', '--no-first-run', '--disable-extensions', '--hide-scrollbars', '--force-device-scale-factor=1',
    '--default-background-color=00000000', `--user-data-dir=${join(work, 'profile')}`, `--window-size=${width},${height}`, `--screenshot=${file}`, pathToFileURL(page).href], { stdio: 'ignore' });
}

// PNG entries inside an ICO file: supported by Windows since Vista.
const ico = files => {
  const images = files.map(([size, file]) => [size, readFileSync(file)]);
  const head = Buffer.alloc(6 + 16 * images.length);
  head.writeUInt16LE(1, 2); head.writeUInt16LE(images.length, 4);
  let offset = head.length;
  images.forEach(([size, data], i) => {
    const at = 6 + 16 * i;
    head[at] = size % 256; head[at + 1] = size % 256;
    head.writeUInt16LE(1, at + 4); head.writeUInt16LE(32, at + 6); head.writeUInt32LE(data.length, at + 8); head.writeUInt32LE(offset, at + 12);
    offset += data.length;
  });
  return Buffer.concat([head, ...images.map(([, data]) => data)]);
};

if (!marks[chosen]) throw new Error(`Unknown mark '${chosen}'. Choose one of: ${Object.keys(marks).join(', ')}`);
mkdirSync(join(out, 'concepts'), { recursive: true });
try {
  for (const key of Object.keys(marks)) writeFileSync(join(out, 'concepts', `${key}.svg`), svg(256, 256, tile(key), `${name} ${key}`, '0 0 24 24'));

  writeFileSync(join(out, 'icon.svg'), svg(256, 256, tile(chosen), name, '0 0 24 24'));
  writeFileSync(join(out, 'icon-small.svg'), svg(32, 32, tile(chosen, true), name, '0 0 24 24'));
  writeFileSync(join(out, 'mark-mono.svg'), svg(256, 256, draw(chosen, 'currentColor', 'currentColor'), name, '0 0 24 24'));
  for (const [theme, text] of [['light', ink], ['dark', paper]])
    writeFileSync(join(out, `logo-${theme}.svg`), svg(330, 72, `<g transform="translate(4 4) scale(2.6667)">${tile(chosen)}</g>${word(text, 84, 50, 40)}`));

  const sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256].map(size => {
    const file = join(work, `${size}.png`);
    render(svg(size, size, tile(chosen, size <= 32), name, '0 0 24 24'), size, size, file);
    return [size, file];
  });
  writeFileSync(join(repo, 'src/RolloutBay.Desktop/app.ico'), ico(sizes));
  writeFileSync(join(repo, 'src/RolloutBay.Desktop/Themes/Brand.xaml'), xaml(chosen));
  writeFileSync(join(out, 'icon-256.png'), readFileSync(sizes.at(-1)[1]));

  // One picture to compare the concepts, also at taskbar size and in one colour.
  const cell = (key, i) => {
    const x = 40 + i * 290;
    const at = (dx, dy, s, body) => `<svg x="${x + dx}" y="${dy}" width="${s}" height="${s}" viewBox="0 0 24 24">${body}</svg>`;
    return at(0, 96, 176, tile(key)) + at(0, 300, 48, tile(key)) + at(64, 308, 32, tile(key, true)) + at(112, 312, 24, tile(key, true)) + at(152, 316, 16, tile(key, true))
      + at(0, 372, 56, draw(key, ink, ink)) + at(72, 372, 56, draw(key, blue, '#B45309'))
      + `<text x="${x}" y="70" font-family="Segoe UI" font-size="22" font-weight="600" fill="${ink}">${String.fromCharCode(65 + i)}  ${key}</text>`;
  };
  render(svg(1200, 460, `<rect width="1200" height="460" fill="#fff"/>${['bay-door', 'r-dock', 'tiles-dock', 'arc-bay'].map(cell).join('')}`), 1200, 460, join(out, 'concepts/overview.png'));

  // The readings of r-dock side by side: tile, small sizes, one colour, and the full logo on a light and a dark ground.
  const row = (key, i) => {
    const x = 40 + (i % 3) * 400, y = 30 + Math.floor(i / 3) * 430;
    const at = (dx, dy, s, body) => `<svg x="${x + dx}" y="${y + dy}" width="${s}" height="${s}" viewBox="0 0 24 24">${body}</svg>`;
    const logo = (dx, ground, text) => `<g transform="translate(${x + dx} ${y + 316})"><rect width="172" height="72" rx="10" fill="${ground}"/><svg x="14" y="18" width="36" height="36" viewBox="0 0 24 24">${tile(key)}</svg>${word(text, 59, 43, 20)}</g>`;
    return `<text x="${x}" y="${y + 18}" font-family="Segoe UI" font-size="22" font-weight="600" fill="${ink}">${i ? `${i}  ` : ''}${key}${key === chosen ? ' (now)' : ''}</text>`
      + at(0, 36, 200, tile(key)) + at(224, 36, 48, tile(key)) + at(224, 98, 32, tile(key, true)) + at(224, 144, 24, tile(key, true)) + at(224, 182, 16, tile(key, true))
      + at(296, 36, 60, draw(key, ink, ink)) + `<rect x="${x + 290}" y="${y + 112}" width="72" height="72" rx="10" fill="${ink}"/>` + at(296, 118, 60, draw(key, paper, amber))
      + `<g transform="translate(0 -52)">${logo(0, '#F1F5F9', ink)}${logo(184, ink, paper)}</g>`;
  };
  render(svg(1220, 850, `<rect width="1220" height="850" fill="#fff"/>${family.map(row).join('')}`), 1220, 850, join(out, 'concepts/r-dock-family.png'));
  console.log(`Brand files written for mark '${chosen}' and name '${name}'`);
} finally {
  rmSync(work, { recursive: true, force: true, maxRetries: 5, retryDelay: 300 });
}
