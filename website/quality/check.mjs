import { createServer } from 'node:http';
import { readFile, stat } from 'node:fs/promises';
import { extname, resolve, sep } from 'node:path';
import { once } from 'node:events';
import lighthouse from 'lighthouse';
import desktop from 'lighthouse/core/config/desktop-config.js';
import { launch } from 'chrome-launcher';

// Audit the static build over loopback. Never request a deployed site or follow a production redirect.
const root = resolve('website/dist');
const types = { '.html': 'text/html; charset=utf-8', '.css': 'text/css', '.svg': 'image/svg+xml',
  '.png': 'image/png', '.xml': 'application/xml', '.txt': 'text/plain', '.ico': 'image/x-icon' };
const server = createServer(async (request, response) => {
  try {
    const path = decodeURIComponent(new URL(request.url, 'http://localhost').pathname);
    let file = resolve(root, '.' + path);
    if (file !== root && !file.startsWith(root + sep)) { response.writeHead(403).end(); return; }
    if ((await stat(file)).isDirectory()) file = resolve(file, 'index.html');
    const data = await readFile(file);
    response.writeHead(200, { 'Content-Type': types[extname(file)] ?? 'application/octet-stream' });
    response.end(data);
  } catch { response.writeHead(404).end(); }
});

const pages = ['/', '/fi/', '/guide/', '/download/'];
const minimum = { accessibility: 1, seo: 0.95 };
server.listen(0, '127.0.0.1');
await once(server, 'listening');
let chrome;
try {
  chrome = await launch({ chromeFlags: ['--headless', '--disable-gpu', '--disable-background-networking'] });
  for (const [mode, config] of [['mobile', undefined], ['desktop', desktop]]) {
    for (const path of pages) {
      const url = `http://127.0.0.1:${server.address().port}${path}`;
      const { lhr } = await lighthouse(url, {
        port: chrome.port, onlyCategories: Object.keys(minimum), throttlingMethod: 'provided', logLevel: 'error',
      }, config);
      if (lhr.runtimeError || lhr.finalDisplayedUrl !== url || lhr.configSettings.formFactor !== mode) {
        throw new Error(`${mode} ${path} could not be audited: ${lhr.runtimeError?.message ?? lhr.finalDisplayedUrl}`);
      }
      for (const [id, threshold] of Object.entries(minimum)) {
        const category = lhr.categories[id];
        const failed = category.auditRefs.map(ref => lhr.audits[ref.id])
          .filter(audit => audit.scoreDisplayMode === 'error' || audit.score !== null && audit.score < 1);
        console.log(`${mode} ${path} ${id} ${category.score}`);
        if (category.score === null || category.score < threshold || failed.some(audit => audit.scoreDisplayMode === 'error')) {
          process.exitCode = 1;
          for (const audit of failed) {
            console.error(`${audit.id}: ${audit.errorMessage ?? audit.title}`);
            for (const item of audit.details?.items ?? []) if (item.node?.selector) console.error(item.node.selector);
          }
        }
      }
    }
  }
} finally {
  server.close();
  await chrome?.kill();
}
