// Makes assets/brand/social-preview.png (1280 x 640), the picture GitHub and chat apps show for a link to the repository.
//   node scripts/brand/build-social.mjs
// Run build-brand.mjs first, and take new screenshots when the interface changes. Needs Node.js and Microsoft Edge; no network.
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const edge = 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
const data = (file, type) => `data:${type};base64,${readFileSync(join(root, file)).toString('base64')}`;
const work = mkdtempSync(join(tmpdir(), 'rolloutbay-social-'));

const html = `<!doctype html><meta charset="utf-8"><style>
  body { margin: 0; width: 1280px; height: 640px; overflow: hidden; position: relative; background: #1D4ED8; color: #fff;
         font-family: 'Segoe UI Variable Display', 'Segoe UI', sans-serif; }
  header { position: absolute; left: 64px; top: 64px; display: flex; align-items: center; gap: 16px; font-size: 34px; font-weight: 600; }
  header img { width: 60px; height: 60px; border-radius: 14px; box-shadow: 0 0 0 2px #ffffff40; }
  h1 { position: absolute; left: 64px; top: 176px; width: 470px; margin: 0; font-size: 58px; line-height: 1.08; font-weight: 600; letter-spacing: -1.2px; }
  p { position: absolute; left: 64px; bottom: 60px; width: 440px; margin: 0; font-size: 25px; line-height: 1.4; color: #DBE6FF; }
  .shot { position: absolute; left: 560px; top: 92px; width: 960px; border-radius: 12px; box-shadow: 0 24px 60px #0B1F5C99; }
</style>
<header><img src="${data('assets/brand/icon.svg', 'image/svg+xml')}">RolloutBay</header>
<h1>A new<br>Windows PC,<br>ready for work.</h1>
<p>Choose a set of apps and press Install. Free and open source.</p>
<img class="shot" src="${data('assets/screenshots/home-en-light.png', 'image/png')}">`;

try {
  const page = join(work, 'social.html');
  writeFileSync(page, html);
  execFileSync(edge, ['--headless=new', '--disable-gpu', '--no-first-run', '--disable-extensions', '--hide-scrollbars',
    '--force-device-scale-factor=1', `--user-data-dir=${join(work, 'profile')}`, '--window-size=1280,640',
    `--screenshot=${join(root, 'assets/brand/social-preview.png')}`, pathToFileURL(page).href], { stdio: 'ignore', timeout: 60000 });
} finally {
  rmSync(work, { recursive: true, force: true, maxRetries: 5, retryDelay: 300 });
}
