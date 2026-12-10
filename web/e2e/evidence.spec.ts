import { randomBytes } from 'node:crypto';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Page } from '@playwright/test';
import { accounts, expect, signIn, test } from './fixtures';

// The evidence page against the real backend: a file goes up, is hashed, recorded and parsed, and the page
// shows each step from what the server says. One case for the file, used by the tests in order.

const caseName = 'evidence run';
const sample = join(import.meta.dirname, '..', '..', 'fixtures', 'nginx', 'sample.log');
const scratch = join(import.meta.dirname, '..', 'test-results', 'evidence-files');
const CHUNK = 16 * 1024 * 1024;

/** A log of its own for every run, a little over two chunks long, so an upload of it can be cut between them. */
function bigLog(name: string): string {
  mkdirSync(scratch, { recursive: true });
  const salt = randomBytes(6).toString('hex');
  const line = (i: number) => `198.51.100.${i % 250} - - [07/Nov/2026:06:20:05 +0000] "GET /run/${salt}/${i} HTTP/1.1" 200 ${1000 + (i % 9000)} "-" "curl/8.5.0"\n`;
  const parts: string[] = [];
  let size = 0;
  for (let i = 0; size < 2 * CHUNK + 4 * 1024 * 1024; i++) {
    const text = line(i);
    parts.push(text);
    size += text.length;
  }
  const path = join(scratch, name);
  writeFileSync(path, parts.join(''));
  return path;
}

async function openCase(page: Page, account = accounts.owner()): Promise<void> {
  await page.goto('/login');
  await signIn(page, account);
  await page.getByRole('link', { name: caseName }).first().click();
  await expect(page.getByRole('heading', { name: caseName })).toBeVisible();
}

const fileRow = (page: Page, name: string) => page.getByRole('row').filter({ hasText: name });

test.describe.configure({ mode: 'serial' });

test('a file is uploaded, verified, recorded and parsed, and the page follows it', async ({ page }) => {
  await page.goto('/login');
  await signIn(page, accounts.owner());
  await page.getByRole('button', { name: 'New case' }).first().click();
  await page.getByRole('dialog').getByLabel('Name').fill(caseName);
  await page.getByRole('dialog').getByRole('button', { name: 'Create case' }).click();
  await page.getByRole('link', { name: caseName }).click();

  await expect(page.getByText('Add the first evidence files')).toBeVisible();
  await page.getByLabel('Files to add').setInputFiles(sample);

  // The upload row leaves once the file is recorded; the file is then a row of the list, with its hash.
  const row = fileRow(page, 'sample.log');
  await expect(row).toBeVisible({ timeout: 30_000 });
  await expect(row).toContainText('Parsed', { timeout: 60_000 });
  await expect(row).toContainText('nginx');
  await expect(page.getByRole('region', { name: 'Uploads' })).toHaveCount(0);

  const overview = page.getByRole('region', { name: 'Case overview' });
  await expect(overview).toContainText('1 file');
  await expect(overview).toContainText('Nothing waits');
  await expect(overview).toContainText('Field statistics');
});

test('the same bytes again are answered "already in this case", with a way to the file', async ({ page }) => {
  await openCase(page);
  await page.getByLabel('Files to add').setInputFiles(sample);

  const uploadsList = page.getByRole('region', { name: 'Uploads' });
  await expect(uploadsList).toContainText('Already in this case', { timeout: 30_000 });
  await uploadsList.getByRole('button', { name: 'Show the file' }).click();
  await expect(fileRow(page, 'sample.log')).toHaveCount(1);
  await expect(page.getByRole('button', { name: 'Clear the filter' })).toBeVisible();
});

test('a packet capture is refused with the reason of the server, and nothing is listed', async ({ page }) => {
  await openCase(page);
  // The magic number of a capture file, then filler: the server knows it by its first bytes.
  const capture = Buffer.concat([Buffer.from('d4c3b2a1020004000000000000000000ffff000001000000', 'hex'), randomBytes(256)]);
  await page.getByLabel('Files to add').setInputFiles({ name: 'trace.pcap', mimeType: 'application/octet-stream', buffer: capture });

  const uploadsList = page.getByRole('region', { name: 'Uploads' });
  await expect(uploadsList).toContainText('Not taken. Nothing was stored', { timeout: 30_000 });
  await expect(fileRow(page, 'trace.pcap')).toHaveCount(0);
});

test('an upload whose connection is cut goes on from the offset the server holds', async ({ page }) => {
  const path = bigLog('cut.log');
  const seen: string[] = [];
  let cut = false;
  await page.route('**/api/v1/cases/*/uploads/*', async (route) => {
    const request = route.request();
    if (request.method() !== 'GET') {
      seen.push(`${request.method()} ${request.headers()['upload-offset'] ?? ''}`.trim());
    }
    // The second chunk never reaches the server: the connection goes away under it, once.
    if (request.method() === 'PATCH' && request.headers()['upload-offset'] === String(CHUNK) && !cut) {
      cut = true;
      await route.abort('connectionreset');
      return;
    }
    await route.continue();
  });

  await openCase(page);
  await page.getByLabel('Files to add').setInputFiles(path);
  await expect(page.getByRole('region', { name: 'Uploads' })).toContainText('Connection lost', { timeout: 60_000 });

  const row = fileRow(page, 'cut.log');
  await expect(row).toBeVisible({ timeout: 120_000 });
  await expect(row).toContainText('Parsed', { timeout: 120_000 });

  // First chunk, the cut chunk, a question to the server, the same chunk from the offset it answered, the rest.
  expect(cut).toBe(true);
  expect(seen).toEqual(['PATCH 0', `PATCH ${CHUNK}`, 'HEAD', `PATCH ${CHUNK}`, `PATCH ${2 * CHUNK}`]);
});

test('an upload survives a reload: the page knows how far it got and goes on once the file is chosen again', async ({ page }) => {
  const path = bigLog('reload.log');
  let hold = true;
  await page.route('**/api/v1/cases/*/uploads/*', async (route) => {
    // The second chunk waits, so the reload happens with the upload in flight.
    if (hold && route.request().method() === 'PATCH' && route.request().headers()['upload-offset'] === String(CHUNK)) {
      await new Promise((resolve) => setTimeout(resolve, 60_000));
      await route.abort().catch(() => undefined);
      return;
    }
    await route.continue();
  });

  await openCase(page);
  await page.getByLabel('Files to add').setInputFiles(path);
  const uploadsList = page.getByRole('region', { name: 'Uploads' });
  await expect(uploadsList.getByRole('progressbar')).toHaveAttribute('value', /^(4[0-9]|[5-9][0-9])$/, { timeout: 60_000 });

  hold = false;
  page.once('dialog', (dialog) => void dialog.accept());
  await page.reload();

  await expect(uploadsList).toContainText('Interrupted by a reload of the page', { timeout: 30_000 });
  await expect(uploadsList).toContainText('reload.log');
  await expect(uploadsList.getByRole('progressbar')).toHaveAttribute('value', /^4[0-9]$/);

  await page.getByLabel('The file reload.log again').setInputFiles(path);
  const row = fileRow(page, 'reload.log');
  await expect(row).toBeVisible({ timeout: 120_000 });
  await expect(row).toContainText('Parsed', { timeout: 120_000 });
});

test('closing the tab with an upload in flight asks first', async ({ page }) => {
  const path = bigLog('leave.log');
  await page.route('**/api/v1/cases/*/uploads/*', async (route) => {
    if (route.request().method() === 'PATCH') {
      await new Promise((resolve) => setTimeout(resolve, 30_000));
      await route.abort().catch(() => undefined);
      return;
    }
    await route.continue();
  });
  await openCase(page);
  await page.getByLabel('Files to add').setInputFiles(path);
  await expect(page.getByRole('region', { name: 'Uploads' })).toContainText('leave.log');

  const asked = new Promise<string>((resolve) => {
    page.once('dialog', (dialog) => {
      resolve(dialog.type());
      // Stay: the upload is cancelled by the test below, not by leaving.
      void dialog.dismiss();
    });
  });
  await page.close({ runBeforeUnload: true });
  expect(await asked).toBe('beforeunload');
});

test('a file that is not text is kept with its reason, counted, and parsed as text by one action', async ({ page }) => {
  await openCase(page);
  // Bytes without any pattern: no signature, no name that says what it is, and no part that reads as text.
  await page.getByLabel('Files to add').setInputFiles({ name: 'blob.dat', mimeType: 'application/octet-stream', buffer: randomBytes(8192) });
  const row = fileRow(page, 'blob.dat');
  await expect(row).toContainText('Kept, not a log', { timeout: 30_000 });
  await expect(row).toContainText('no part of it reads as text');
  await expect(page.getByRole('region', { name: 'Case overview' }).getByRole('button', { name: /^not a log 1$/ })).toBeVisible();

  await row.getByRole('button', { name: 'Parse blob.dat as text' }).click();
  await expect(row).toContainText('Parsed', { timeout: 60_000 });
  await expect(row).toContainText('override');
  await expect(row.getByRole('button', { name: /Parse/ })).toHaveCount(0);
});

/** Access lines in a layout of a site's own: combined with a token after the address and fields behind the user agent. No built-in layout fits them; the nginx source derives the layout. */
function addedTokenLog(lines: number): Buffer {
  const text: string[] = [];
  for (let i = 0; i < lines; i++) {
    const code = i % 10 === 9 ? '-' : ['RO', 'DE', 'US', 'FR'][i % 4];
    text.push(`203.0.113.${(i % 200) + 1} ${code} - - [01/Mar/2026:00:${String(Math.floor(i / 60) % 60).padStart(2, '0')}:${String(i % 60).padStart(2, '0')} +0200] "GET /added/${i} HTTP/1.1" 200 ${512 + i} "-" "curl/8.11.0" "-" "www.example.com" 0.004 0.003 443 ${512 + i} TLSv1.3 - MISS\n`);
  }
  return Buffer.from(text.join(''));
}

/** Access lines with the user agent before the status: the time in brackets and the quoted request are there, and no layout of the nginx source reads the rest. */
function reorderedLog(lines: number): Buffer {
  const text: string[] = [];
  for (let i = 0; i < lines; i++) {
    text.push(`203.0.113.${(i % 200) + 1} - - [01/Mar/2026:00:${String(Math.floor(i / 60) % 60).padStart(2, '0')}:${String(i % 60).padStart(2, '0')} +0200] "GET /site/${i} HTTP/1.1" "curl/8.11.0" 200 ${512 + i}\n`);
  }
  return Buffer.from(text.join(''));
}

/** A combined log in which one line in twenty-one has a date that does not exist. */
function mostlyGoodLog(good: number, bad: number): Buffer {
  const text: string[] = [];
  for (let i = 0; i < good; i++) {
    text.push(`198.51.100.${(i % 200) + 1} - - [02/Mar/2026:${String(Math.floor(i / 3600) % 24).padStart(2, '0')}:${String(Math.floor(i / 60) % 60).padStart(2, '0')}:${String(i % 60).padStart(2, '0')} +0000] "GET /good/${i} HTTP/1.1" 200 ${100 + i} "-" "curl/8.11.0"\n`);
    if (i < bad) {
      text.push(`198.51.100.9 - - [31/Feb/2026:00:00:00 +0000] "GET /bad/${i} HTTP/1.1" 200 10 "-" "curl/8.11.0"\n`);
    }
  }
  return Buffer.from(text.join(''));
}

test('a file its source read badly says so in place of the tick, is counted, and leads to its rejected lines', async ({ page }) => {
  await openCase(page);
  await page.getByLabel('Files to add').setInputFiles([
    { name: 'site.log', mimeType: 'text/plain', buffer: reorderedLog(300) },
    { name: 'added.log', mimeType: 'text/plain', buffer: addedTokenLog(300) },
    { name: 'mostly.log', mimeType: 'text/plain', buffer: mostlyGoodLog(3000, 150) },
    { name: 'worker.out', mimeType: 'text/plain', buffer: Buffer.from(Array.from({ length: 200 }, (_, i) => `worker ${i} started, queue depth ${(i * 3) % 17}\n`).join('')) },
  ]);

  // Combined with one token added: the layout is derived, every line is a typed row, and the file stays
  // "probable" because the added token has no name.
  const added = fileRow(page, 'added.log');
  await expect(added).toContainText('nginx combined+1 70% probable', { timeout: 60_000 });
  await expect(added.locator('path[d="M5 12.5 10 17.5 19 7.5"]')).toHaveCount(1, { timeout: 60_000 });
  await expect(added.getByRole('cell').nth(6)).toHaveText('300');
  await expect(added.getByRole('cell').nth(7)).toHaveText('0');

  // The nginx source has the shape of these lines and no layout for them. It would reject every one, so the
  // file is read as text, each line with its time, and its row says why.
  const site = fileRow(page, 'site.log');
  const tick = 'path[d="M5 12.5 10 17.5 19 7.5"]';
  await expect(site).toContainText('layout not known, read as text', { timeout: 60_000 });
  await expect(site).toContainText('generic');
  await expect(site.locator(tick)).toHaveCount(1, { timeout: 60_000 });
  await expect(site).not.toContainText('Not understood');

  // A person names the nginx source for it all the same, through the route the interface uses. Every line is
  // rejected then: the file is parsed, and what stands in its row is what the source made of it.
  const caseId = new URL(page.url()).pathname.split('/').pop() ?? '';
  const me = (await (await page.request.get('/api/v1/auth/me')).json()) as { csrf_token: string };
  const listed = ((await (await page.request.get(`/api/v1/cases/${caseId}/files?q=site.log`)).json()) as { files: Array<{ id: number; version: number }> }).files[0];
  if (listed === undefined) {
    throw new Error('site.log is not in the file list');
  }
  const named = await page.request.put(`/api/v1/cases/${caseId}/files/${listed.id}/override`, { headers: { 'X-CSRF-Token': me.csrf_token, 'If-Match': String(listed.version) }, data: { source: 'nginx' } });
  expect(named.status()).toBe(202);
  await page.reload();
  await expect(site).toContainText('Not understood: nginx could read none of the lines (no layout fits: 300). They are kept as plain lines, each with the time read from it where it has one.', { timeout: 60_000 });
  await expect(site).toContainText('override');
  await expect(site).not.toContainText('layout not known');
  await expect(site.locator(tick)).toHaveCount(0);
  await expect(fileRow(page, 'sample.log').locator(tick)).toHaveCount(1);

  const mostly = fileRow(page, 'mostly.log');
  await expect(mostly).toContainText('Parsed, 4 % of lines not understood (bad timestamp: 150)', { timeout: 60_000 });
  await expect(mostly.locator(tick)).toHaveCount(0);

  const worker = fileRow(page, 'worker.out');
  await expect(worker).toContainText('No time was read from 100 % of its lines: those rows carry the time the file was uploaded', { timeout: 60_000 });
  await expect(worker.locator(tick)).toHaveCount(0);
  await expect(worker.getByRole('link', { name: 'Show the rejected lines' })).toHaveCount(0);

  const overview = page.getByRole('region', { name: 'Case overview' });
  await expect(overview).toContainText('not understood 1');
  await expect(overview).toContainText('many rejected lines 1');
  // Two files: this one, and the bytes of the test before, which were parsed as text and hold no time either.
  await expect(fileRow(page, 'blob.dat')).toContainText('those rows carry the time the file was uploaded');
  await expect(overview).toContainText('time from the file 2');

  // The rejected lines of the one file, all of them, each with the time read from it: the link asks for every time there is.
  await site.getByRole('link', { name: 'Show the rejected lines' }).click();
  await expect(page.getByRole('region', { name: 'Events' })).toContainText('GET /site/', { timeout: 30_000 });
  await expect(page.getByRole('region', { name: 'Events' })).toContainText(/of 300 events/);
  await page.goBack();

  // This build's version of the source parsed the file, so the same parse again would write the same rows:
  // no "Parse again" is offered, only the other ways to read the file.
  const again = fileRow(page, 'site.log');
  await expect(again.getByRole('button', { name: 'Parse site.log as text' })).toBeVisible();
  await expect(again.getByRole('combobox', { name: 'Another source for site.log' })).toBeVisible();
  await expect(again.getByRole('button', { name: /again/ })).toHaveCount(0);
  await expect(again).not.toContainText('version');

  // A person's answer to it: parse the file as text. Nothing is rejected then, and the tick is back.
  await again.getByRole('button', { name: 'Parse site.log as text' }).click();
  await expect(again).toContainText('override', { timeout: 60_000 });
  await expect(again.locator(tick)).toHaveCount(1, { timeout: 60_000 });
  await expect(again).not.toContainText('Not understood');
  await expect(page.getByRole('region', { name: 'Case overview' })).not.toContainText('not understood');
});

test('a file parsed under a misread zone offset says so, and where the zone is set', async ({ page }) => {
  // No call of the API stores a short offset any more, so the mark is put into the server's own answer here:
  // the list is the real one, with the flag and the stored text of such a file on its first row.
  await page.route(/\/api\/v1\/cases\/\d+\/files(\?|$)/, async (route) => {
    const response = await route.fetch();
    const body = (await response.json()) as { files: { original_name: string; timezone: string | null; flags: string[] }[] };
    const file = body.files.find((f) => f.original_name === 'sample.log');
    if (file !== undefined) {
      file.timezone = '+2';
      file.flags = [...file.flags, 'zone_misread'];
    }
    await route.fulfill({ response, json: body });
  });
  await openCase(page);

  const row = fileRow(page, 'sample.log');
  await expect(row.locator('td.c-flags')).toContainText('zone offset misread');
  await expect(row.getByText('To clear this, set the zone again through the API')).toBeInViewport({ ratio: 1 });
  const shots = join(import.meta.dirname, '..', '..', 'test-logs', 'zone-misread');
  mkdirSync(shots, { recursive: true });
  await page.screenshot({ path: join(shots, 'evidence-page.png'), fullPage: true });
});

test('a read-only member reads the files and has no way to upload', async ({ page }) => {
  await openCase(page);
  const address = new URL(page.url()).pathname;
  const caseId = address.split('/').pop() ?? '';

  // The owner shares the case, read-only, through the API the interface will use for it.
  const me = (await (await page.request.get('/api/v1/auth/me')).json()) as { csrf_token: string };
  const shared = await page.request.post(`/api/v1/cases/${caseId}/members`, { headers: { 'X-CSRF-Token': me.csrf_token }, data: { user: accounts.other().name, role: 'ro' } });
  expect(shared.status()).toBe(201);
  await page.getByRole('button', { name: /Signed in as/ }).click();
  await page.getByRole('menuitem', { name: 'Sign out' }).click();

  await signIn(page, accounts.other());
  await page.getByRole('link', { name: caseName }).click();
  await expect(page.getByText('Your role in this case is read-only')).toBeVisible();
  await expect(page.getByRole('region', { name: 'Add evidence' })).toHaveCount(0);
  await expect(fileRow(page, 'sample.log')).toBeVisible();
});
