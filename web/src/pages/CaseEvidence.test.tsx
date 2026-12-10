import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { setCsrfToken } from '../api/http';
import { App } from '../app/App';
import { dashboard, fakeServer, fileRecord, problem, session } from '../test-server';
import { uploads } from '../upload/queue';

const ME = { 'GET /api/v1/auth/me': { status: 200, body: session } };
const FILES = '/api/v1/cases/7/files';

function open(routes: Parameters<typeof fakeServer>[0]) {
  const server = fakeServer({ ...ME, ...routes });
  window.history.replaceState(null, '', '/cases/7');
  render(<App />);
  return server;
}

afterEach(() => {
  uploads.forget();
  setCsrfToken(undefined);
  vi.unstubAllGlobals();
});

describe('the evidence page of a case', () => {
  it('shows the case, its span, its queue, its statistics and its files as the server reports them', async () => {
    open({ 'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard() }, [`GET ${FILES}`]: { status: 200, body: { files: [fileRecord()], next_after: null } } });

    expect(await screen.findByRole('heading', { name: 'payroll portal' })).toBeInTheDocument();
    const overview = screen.getByRole('region', { name: 'Case overview' });
    expect(overview).toHaveTextContent('2026-10-01 00:00 UTC to 2026-10-08 23:59 UTC');
    expect(overview).toHaveTextContent('1 file · 2.00 KiB arrived · 36 rows · 2 rejected lines');
    expect(overview).toHaveTextContent('Nothing waits');
    expect(overview).toHaveTextContent('Field statistics');
    expect(overview).toHaveTextContent('Current · computed 2026-11-18 09:14 UTC');

    const row = (await screen.findByText('access.log')).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('web-01');
    expect(row).toHaveTextContent('nginx combined 99%');
    expect(row).toHaveTextContent('a3f1c29b7d…e07b');
    expect(row).toHaveTextContent('Parsed');
    expect(screen.getByRole('region', { name: 'Add evidence' })).toBeInTheDocument();
  });

  it('shows the events a default search leaves out beside the span: undated and future-dated', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard({ span: { from: '2026-10-01T00:00:04Z', to: '2026-10-08T23:59:58Z', undated_events: 12, future_events: 1 } }) },
      [`GET ${FILES}`]: { status: 200, body: { files: [], next_after: null } },
    });
    const overview = await screen.findByRole('region', { name: 'Case overview' });
    expect(overview).toHaveTextContent('12 events without a usable time');
    expect(overview).toHaveTextContent('1 event dated after their file arrived');
  });

  it.each([
    ['skipped', 'the case holds more rows than the limit of the statistics', 'Skipped'],
    ['timed_out', 'the run passed its time limit', 'Timed out'],
    ['failed', 'the event store did not answer', 'Failed'],
    ['none', null, 'Not computed yet'],
  ])('shows the statistics state %s with its reason', async (state, reason, words) => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard({ statistics: { state, pending: true, computed_at: null, reason } }) },
      [`GET ${FILES}`]: { status: 200, body: { files: [], next_after: null } },
    });
    const overview = await screen.findByRole('region', { name: 'Case overview' });
    expect(overview).toHaveTextContent(`${words} · a new run is pending`);
    if (reason !== null) {
      expect(overview).toHaveTextContent(reason);
    }
  });

  it('shows a quarantined file as its own state, marked, and counts it among the things to look at', async () => {
    const server = open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard({ files: { total: 2, arrived: 2, bytes_arrived: 4096, by_state: { parsed: 1, quarantined: 1 }, by_kind: { log: 2 }, rows: 36, rejects: 2, flags: { quarantined: 1, year_assumed: 1 } } }) },
      [`GET ${FILES}`]: { status: 200, body: { files: [fileRecord(), fileRecord({ id: 12, original_name: 'auth.log', state: 'quarantined', quarantined: true, flags: ['year_assumed', 'timezone_assumed'] })], next_after: null } },
    });
    const user = userEvent.setup();

    const row = (await screen.findByText('auth.log')).closest('tr') as HTMLElement;
    expect(row).toHaveClass('row-err');
    expect(row).toHaveTextContent('Quarantined');
    expect(row).toHaveTextContent('year assumed');
    expect(row).toHaveTextContent('zone assumed');

    // The count is a way to the files it counts.
    await user.click(screen.getByTitle('Show these files'));
    await vi.waitFor(() => {
      expect(server.sent.some((s) => s.path.includes('state=quarantined'))).toBe(true);
    });
    // A flag the list cannot filter by is a plain count.
    expect(within(screen.getByRole('region', { name: 'Case overview' })).queryByRole('button', { name: /year assumed/ })).toBeNull();
  });

  it('says of a file parsed under a misread zone offset what may be wrong and where the zone is set', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard() },
      [`GET ${FILES}`]: { status: 200, body: { files: [fileRecord({ timezone: '+2', flags: ['zone_misread'] }), fileRecord({ id: 12, original_name: 'auth.log', timezone: null, flags: ['zone_misread'] })], next_after: null } },
    });

    // The text is the host's: the zone is set there, or on the file.
    const under = (await screen.findByText('auth.log')).closest('tr') as HTMLElement;
    expect(under).toHaveTextContent('on its host or on this file: that parses it again.');

    const row = (await screen.findByText('access.log')).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('zone offset misread');
    expect(row).toHaveTextContent('Its zone offset was stored in a form an earlier version read as days, so times of this file may be wrong. To clear this, set the zone again through the API, written in full like +02:00, on this file: that parses it again.');
  });

  it('shows the job that runs on its file, and the reason of a failed parse from its job', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': {
        status: 200,
        body: dashboard({
          files: { total: 2, arrived: 2, bytes_arrived: 4096, by_state: { received: 1, failed: 1 }, by_kind: { log: 2 }, rows: 0, rejects: 0, flags: {} },
          ingest: { queued: 0, parsing: 1, failed: 1, cancelled: 0, done: 0, paused: null, current: [{ job_id: 5, file_id: 11, kind: 'parse', bytes_read: 512, bytes_total: 2048, rows: 9, rejects: 0, started_at: '2026-11-19T08:32:00Z' }], bytes_done: 0, bytes_total: 4096 },
        }),
      },
      [`GET ${FILES}`]: { status: 200, body: { files: [fileRecord({ state: 'received', rows: 0 }), fileRecord({ id: 12, original_name: 'broken.gz', state: 'failed' })], next_after: null } },
      'GET /api/v1/cases/7/jobs': { status: 200, body: { jobs: [{ id: 6, file_id: 12, kind: 'parse', state: 'failed', message: 'the gzip stream is damaged at byte 1,024' }], next_after: null } },
    });

    const running = (await screen.findByText('access.log')).closest('tr') as HTMLElement;
    expect(within(running).getByRole('progressbar')).toHaveAttribute('value', '25');
    expect(running).toHaveTextContent('25% · 9 rows');
    expect(await screen.findByText('the gzip stream is damaged at byte 1,024')).toBeInTheDocument();
    expect(screen.getByRole('region', { name: 'Case overview' })).toHaveTextContent('0 waiting · 1 being parsed · 1 job failed');
  });

  it('invites the first files when the case is empty and shows no table it would have to invent', async () => {
    open({ 'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard({ files: { total: 0, arrived: 0, bytes_arrived: 0, by_state: {}, by_kind: {}, rows: 0, rejects: 0, flags: {} }, hosts: [], span: { from: null, to: null, undated_events: 0, future_events: 0 } }) } });
    expect(await screen.findByText('Add the first evidence files')).toBeInTheDocument();
    expect(screen.queryByRole('table')).toBeNull();
    expect(screen.queryByRole('region', { name: 'Case overview' })).toBeNull();
  });

  it('gives a read-only member no way to upload and says which role it needs', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard({ case: { id: 7, name: 'payroll portal', state: 'active', my_role: 'ro', owner: 'alice', task: null } }) },
      [`GET ${FILES}`]: { status: 200, body: { files: [fileRecord()], next_after: null } },
    });
    expect(await screen.findByText('Your role in this case is read-only')).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Add evidence' })).toBeNull();
    expect(await screen.findByText('access.log')).toBeInTheDocument();
  });

  it('takes no files into a closed case and says so, without an error', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard({ case: { id: 7, name: 'payroll portal', state: 'closed', my_role: 'owner', owner: 'alice', task: null } }) },
      [`GET ${FILES}`]: { status: 200, body: { files: [fileRecord()], next_after: null } },
    });
    expect(await screen.findByText('This case is closed')).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Add evidence' })).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('says that intake is paused, in the words of the server', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard({ ingest: { queued: 2, parsing: 0, failed: 0, cancelled: 0, done: 1, paused: 'the evidence volume is under its free-space mark', current: [], bytes_done: 0, bytes_total: 0 } }) },
      [`GET ${FILES}`]: { status: 200, body: { files: [fileRecord()], next_after: null } },
    });
    expect(await screen.findByText('Intake is paused')).toBeInTheDocument();
    expect(screen.getByText('the evidence volume is under its free-space mark')).toBeInTheDocument();
  });

  it('pages the file list by the cursor the server gives and filters by a part of a name', async () => {
    const server = open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard({ files: { total: 2, arrived: 2, bytes_arrived: 4096, by_state: { parsed: 2 }, by_kind: { log: 2 }, rows: 72, rejects: 4, flags: {} } }) },
      [`GET ${FILES}?after=0&limit=100`]: { status: 200, body: { files: [fileRecord()], next_after: 11 } },
      [`GET ${FILES}?after=11&limit=100`]: { status: 200, body: { files: [fileRecord({ id: 12, original_name: 'error.log' })], next_after: null } },
      [`GET ${FILES}?after=0&limit=100&q=err`]: { status: 200, body: { files: [fileRecord({ id: 12, original_name: 'error.log' })], next_after: null } },
    });
    const user = userEvent.setup();

    await screen.findByText('access.log');
    expect(screen.queryByText('error.log')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Load 100 more' }));
    expect(await screen.findByText('error.log')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Load 100 more' })).toBeNull();

    await user.type(screen.getByLabelText('Part of a file name'), 'err');
    await vi.waitFor(() => {
      expect(screen.queryByText('access.log')).toBeNull();
    });
    expect(server.sent.some((s) => s.path.endsWith('q=err'))).toBe(true);
  });

  it('keeps the page and says so when the file list cannot be read', async () => {
    open({ 'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard() }, [`GET ${FILES}`]: problem(400, 'bad-request', "state: 'parsd' is not a state") });
    expect(await screen.findByText('The files could not be listed')).toBeInTheDocument();
    expect(screen.getByText("state: 'parsd' is not a state")).toBeInTheDocument();
    expect(screen.getByRole('region', { name: 'Case overview' })).toBeInTheDocument();
  });

  const kept = () => fileRecord({ id: 12, original_name: 'app.log', state: 'artifact', version: 4, detection: { kind: 'artifact', source: null, confidence: 0, layout: null, format: 'unknown-binary', stale: false }, effective: { source: '', options: {}, options_from: {} } });
  const withKept = (role = 'owner', state = 'active') =>
    dashboard({
      case: { id: 7, name: 'payroll portal', state, my_role: role, owner: 'alice', task: null },
      files: { total: 2, arrived: 2, bytes_arrived: 4096, by_state: { parsed: 1, artifact: 1 }, by_kind: { log: 1, artifact: 1 }, rows: 36, rejects: 2, flags: { control_bytes: 1 } },
    });

  it('counts the files kept as "not a log", lists each with its reason, and parses one as text by one action', async () => {
    const server = open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: withKept() },
      [`GET ${FILES}`]: { status: 200, body: { files: [fileRecord({ flags: ['control_bytes'] }), kept()], next_after: null } },
      'PUT /api/v1/cases/7/files/12/override': { status: 202, body: { changed: true } },
    });
    const user = userEvent.setup();

    // The count is in the overview, as a way to those files; a log that holds control bytes is counted beside it.
    const overview = await screen.findByRole('region', { name: 'Case overview' });
    expect(within(overview).getByRole('button', { name: 'not a log 1' })).toHaveAttribute('title', 'Show the files that were kept and not parsed, each with its reason');
    expect(overview).toHaveTextContent('holds control bytes 1');

    const row = (await screen.findByText('app.log')).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('Kept, not a log');
    expect(row).toHaveTextContent('no part of it reads as text');
    expect((await screen.findByText('access.log')).closest('tr')).toHaveTextContent('holds control bytes');

    await user.click(within(row).getByRole('button', { name: 'Parse app.log as text' }));
    await vi.waitFor(() => {
      expect(server.calls('PUT /api/v1/cases/7/files/12/override')).toHaveLength(1);
    });
    const sent = server.calls('PUT /api/v1/cases/7/files/12/override')[0];
    // The generic source, for the version of the record the page was shown.
    expect(sent?.body).toEqual({ source: 'generic' });
    expect(sent?.headers['If-Match']).toBe('"4"');
    expect(sent?.headers['X-CSRF-Token']).toBe('token-1');
  });

  it('says in the words of the server why a file could not be sent to the parser', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: withKept() },
      [`GET ${FILES}`]: { status: 200, body: { files: [kept()], next_after: null } },
      'PUT /api/v1/cases/7/files/12/override': problem(412, 'stale-write', 'file 12 was changed by someone else: read it again'),
    });
    const row = (await screen.findByText('app.log')).closest('tr') as HTMLElement;
    await userEvent.setup().click(within(row).getByRole('button', { name: 'Parse app.log as text' }));
    expect(await within(row).findByText('file 12 was changed by someone else: read it again')).toBeInTheDocument();
  });

  it.each([
    ['ro', 'active'],
    ['owner', 'closed'],
  ])('offers no way to parse a kept file to a %s member of a case that is %s, and still shows the reason', async (role, state) => {
    open({ 'GET /api/v1/cases/7/dashboard': { status: 200, body: withKept(role, state) }, [`GET ${FILES}`]: { status: 200, body: { files: [kept()], next_after: null } } });
    const row = (await screen.findByText('app.log')).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('no part of it reads as text');
    expect(within(row).queryByRole('button', { name: /Parse/ })).toBeNull();
  });

  it('shows the reason of a file with a format of its own by the name of the format', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: withKept() },
      [`GET ${FILES}`]: { status: 200, body: { files: [fileRecord({ id: 13, original_name: 'report.pdf', state: 'artifact', detection: { kind: 'artifact', source: null, confidence: 0, layout: null, format: 'pdf', stale: false } })], next_after: null } },
    });
    expect((await screen.findByText('report.pdf')).closest('tr')).toHaveTextContent('taken for pdf');
  });

  // The path of the tick a parsed file carries: a file its source read badly must not show it.
  const TICK = 'path[d="M5 12.5 10 17.5 19 7.5"]';
  const site = (over: Record<string, unknown> = {}) =>
    fileRecord({
      id: 21,
      original_name: 'site.log',
      version: 2,
      detection: { kind: 'log', source: 'nginx', confidence: 0.6, band: 'probable', layout: null, format: null, stale: false },
      rows: 3021121,
      rejects: 3021121,
      reject_reasons: [{ reason: 'no layout fits', rows: 3021121 }],
      span: { from: null, to: null, undated_events: 3021121, future_events: 0 },
      flags: ['undated', 'not_understood'],
      ...over,
    });
  const mostly = () =>
    fileRecord({ id: 22, original_name: 'mostly.log', rows: 20000, rejects: 700, reject_reasons: [{ reason: 'bad timestamp', rows: 680 }, { reason: 'no request', rows: 20 }], flags: ['rejects_high'] });
  const noTime = () =>
    fileRecord({
      id: 23,
      original_name: 'app.out',
      detection: { kind: 'log', source: 'generic', confidence: 0, band: 'fallback', layout: null, format: null, stale: false },
      effective: { source: 'generic', options: {}, options_from: {} },
      rows: 4081,
      rejects: 0,
      reject_reasons: [],
      time_from_file_rows: 3050,
      flags: ['time_from_file'],
    });
  const withRole = (role: string, state = 'active') => dashboard({ case: { id: 7, name: 'payroll portal', state, my_role: role, owner: 'alice', task: null } });

  it('shows a file its source did not understand as that, with the reasons, the band, no tick and what can be done', async () => {
    const server = open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard({ files: { total: 2, arrived: 2, bytes_arrived: 4096, by_state: { parsed: 2 }, by_kind: { log: 2 }, rows: 3021157, rejects: 3021123, flags: { undated: 1, not_understood: 1, rejects_high: 0, time_from_file: 0 } } }) },
      [`GET ${FILES}`]: { status: 200, body: { files: [fileRecord(), site()], next_after: null } },
      'PUT /api/v1/cases/7/files/21/override': { status: 202, body: { changed: true } },
    });
    const user = userEvent.setup();

    const row = (await screen.findByText('site.log')).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('Not understood: nginx could read none of the lines (no layout fits: 3,021,121). They are kept as plain lines without a time.');
    expect(row).toHaveTextContent('nginx 60% probable');
    expect(row.querySelector(TICK)).toBeNull();
    expect(row).toHaveClass('row-err');
    // A file that was read well keeps its tick, and a confident detection says nothing about its band.
    const fine = (await screen.findByText('access.log')).closest('tr') as HTMLElement;
    expect(fine.querySelector(TICK)).not.toBeNull();
    expect(fine).not.toHaveTextContent('probable');
    expect(fine).not.toHaveTextContent('confident');

    // A rejected line carries the time read from it, or none: the search for them asks for both ranges in one.
    expect(within(row).getByRole('link', { name: 'Show the rejected lines' })).toHaveAttribute(
      'href',
      '/cases/7/search?q=file.id%3D21+reject_reason%3D*&from=1970-01-01T00%3A00%3A00Z&to=9999-12-31T23%3A59%3A59Z',
    );

    // The count is among the things to look at; a flag that counts nothing is not listed.
    const overview = screen.getByRole('region', { name: 'Case overview' });
    expect(overview).toHaveTextContent('not understood 1');
    expect(overview).not.toHaveTextContent('many rejected lines');

    // Another source: chosen first, then sent by its own button, for the version of the record that was shown.
    expect(within(row).queryByRole('button', { name: /Parse site.log as syslog/ })).toBeNull();
    const choice = within(row).getByRole('combobox', { name: 'Another source for site.log' });
    expect(within(choice).getAllByRole('option').map((o) => o.textContent)).toEqual(['Choose another source', 'syslog']);
    await user.selectOptions(choice, 'syslog');
    await user.click(within(row).getByRole('button', { name: 'Parse site.log as syslog' }));
    await vi.waitFor(() => {
      expect(server.calls('PUT /api/v1/cases/7/files/21/override')).toHaveLength(1);
    });
    expect(server.calls('PUT /api/v1/cases/7/files/21/override')[0]?.body).toEqual({ source: 'syslog' });
    expect(server.calls('PUT /api/v1/cases/7/files/21/override')[0]?.headers['If-Match']).toBe('"2"');
  });

  it('parses a file that was not understood as text by one action', async () => {
    const server = open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard() },
      [`GET ${FILES}`]: { status: 200, body: { files: [site()], next_after: null } },
      'PUT /api/v1/cases/7/files/21/override': { status: 202, body: { changed: true } },
    });
    const row = (await screen.findByText('site.log')).closest('tr') as HTMLElement;
    await userEvent.setup().click(within(row).getByRole('button', { name: 'Parse site.log as text' }));
    await vi.waitFor(() => {
      expect(server.calls('PUT /api/v1/cases/7/files/21/override')).toHaveLength(1);
    });
    expect(server.calls('PUT /api/v1/cases/7/files/21/override')[0]?.body).toEqual({ source: 'generic' });
  });

  it('shows a parsed file with many rejected lines as parsed with their share and reasons, and no tick', async () => {
    open({ 'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard() }, [`GET ${FILES}`]: { status: 200, body: { files: [mostly()], next_after: null } } });
    const row = (await screen.findByText('mostly.log')).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('Parsed, 3 % of lines not understood (bad timestamp: 680, no request: 20)');
    expect(row.querySelector(TICK)).toBeNull();
    expect(row).toHaveClass('row-warn');
    expect(within(row).getByRole('link', { name: 'Show the rejected lines' })).toBeInTheDocument();
    expect(within(row).getByRole('button', { name: 'Parse mostly.log as text' })).toBeInTheDocument();
  });

  it('says of a file whose lines gave no time that its rows carry the time of the file, and shows no tick', async () => {
    open({ 'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard() }, [`GET ${FILES}`]: { status: 200, body: { files: [noTime()], next_after: null } } });
    const row = (await screen.findByText('app.out')).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('Parsed');
    // The file came through this interface: the time the server holds for it is when it was uploaded.
    expect(row).toHaveTextContent('No time was read from 74 % of its lines: those rows carry the time the file was uploaded');
    expect(row.querySelector(TICK)).toBeNull();
    // Nothing was rejected and the file is text already: no search for rejects, no "as text", another source only.
    expect(within(row).queryByRole('link', { name: 'Show the rejected lines' })).toBeNull();
    expect(within(row).queryByRole('button', { name: /as text/ })).toBeNull();
    expect(within(within(row).getByRole('combobox', { name: 'Another source for app.out' })).getAllByRole('option').map((o) => o.textContent)).toEqual(['Choose another source', 'nginx', 'syslog']);
  });

  it.each([
    ['a member of an archive', { parent_file_id: 9, root_file_id: 9, archive_path: 'logs.zip!var/log/app.out' }, 'var/log/app.out'],
    ['a file read from a disk', { source: 'cli' }, 'app.out'],
    ['a file a watched folder received', { source: 'sftp' }, 'app.out'],
  ])('names the time as the one the file came with for %s', async (_, over, shown) => {
    open({ 'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard() }, [`GET ${FILES}`]: { status: 200, body: { files: [{ ...noTime(), ...over }], next_after: null } } });
    const row = (await screen.findByText(new RegExp(`${shown.replaceAll('.', '\\.')}$`))).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('No time was read from 74 % of its lines: those rows carry the modification time the file came with');
    expect(row).not.toHaveTextContent('uploaded');
  });

  it('says the share a source could read when it is not zero, and "under 1 %" for a share that rounds to nothing', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard() },
      [`GET ${FILES}`]: {
        status: 200,
        body: {
          files: [
            site({ id: 31, original_name: 'some.log', rows: 1000, rejects: 880, reject_reasons: [{ reason: 'no layout fits', rows: 880 }] }),
            site({ id: 32, original_name: 'few.log', rows: 1000, rejects: 997, reject_reasons: [{ reason: 'no layout fits', rows: 997 }] }),
          ],
          next_after: null,
        },
      },
    });
    expect((await screen.findByText('some.log')).closest('tr')).toHaveTextContent('Not understood: nginx could read 12 % of the lines (no layout fits: 880). They are kept as plain lines without a time.');
    expect((await screen.findByText('few.log')).closest('tr')).toHaveTextContent('Not understood: nginx could read under 1 % of the lines (no layout fits: 997).');
  });

  it.each([
    ['ro', 'active'],
    ['owner', 'closed'],
  ])('shows a %s member of a case that is %s what the parse said and the way to the lines, and offers no change', async (role, state) => {
    open({ 'GET /api/v1/cases/7/dashboard': { status: 200, body: withRole(role, state) }, [`GET ${FILES}`]: { status: 200, body: { files: [site()], next_after: null } } });
    const row = (await screen.findByText('site.log')).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('Not understood: nginx could read none of the lines');
    expect(within(row).getByRole('link', { name: 'Show the rejected lines' })).toBeInTheDocument();
    expect(within(row).queryByRole('button', { name: /Parse/ })).toBeNull();
    expect(within(row).queryByRole('combobox')).toBeNull();
  });

  it('says why another source could not be named, in the words of the server', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard() },
      [`GET ${FILES}`]: { status: 200, body: { files: [site()], next_after: null } },
      'PUT /api/v1/cases/7/files/21/override': problem(412, 'stale-write', 'file 21 was changed by someone else: read it again'),
    });
    const row = (await screen.findByText('site.log')).closest('tr') as HTMLElement;
    await userEvent.setup().click(within(row).getByRole('button', { name: 'Parse site.log as text' }));
    expect(await within(row).findByText('file 21 was changed by someone else: read it again')).toBeInTheDocument();
  });

  it('says which version of its source parsed a file and parses it again only on the button, with no change of its settings', async () => {
    const older = site({ parsed_by: { source: 'nginx', version: 2, current_version: 3 }, flags: ['undated', 'not_understood', 'parser_outdated'] });
    const unrecorded = site({ id: 22, original_name: 'before.log', parsed_by: null });
    const current = site({ id: 23, original_name: 'dated.log', span: { from: '2026-03-01T00:00:00Z', to: '2026-03-02T00:00:00Z', undated_events: 0, future_events: 0 }, flags: ['not_understood'] });
    const server = open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard() },
      [`GET ${FILES}`]: { status: 200, body: { files: [older, unrecorded, current, fileRecord()], next_after: null } },
      'POST /api/v1/cases/7/files/21/reparse': { status: 202, body: { changed: false } },
    });
    // An older version of the source wrote these rows: both versions are named.
    const row = (await screen.findByText('site.log')).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('They are kept as plain lines without a time.');
    expect(row).toHaveTextContent('Parsed by version 2 of nginx, which is now at version 3.');
    expect(row).not.toHaveTextContent('If an older version');
    // A parse from before the version was recorded says that, and is offered a new parse for what it rejected.
    const before = (await screen.findByText('before.log')).closest('tr') as HTMLElement;
    expect(before).toHaveTextContent('Which version of nginx parsed this file was not recorded.');
    expect(within(before).getByRole('button', { name: 'Parse before.log again' })).toBeInTheDocument();
    // A parse by this version says nothing of versions, and the same parse again would give the same rows: a
    // file it did not understand is offered the other ways to read it, and no "Parse again".
    const fresh = (await screen.findByText('dated.log')).closest('tr') as HTMLElement;
    expect(fresh).toHaveTextContent('They are kept as plain lines, each with the time read from it where it has one.');
    expect(fresh).not.toHaveTextContent('version');
    expect(within(fresh).queryByRole('button', { name: /again/ })).toBeNull();
    expect(within(fresh).getByRole('button', { name: 'Parse dated.log as text' })).toBeInTheDocument();
    expect(within(fresh).getByRole('combobox', { name: 'Another source for dated.log' })).toBeInTheDocument();
    // A file that was read well by this version is offered nothing.
    const fine = (await screen.findByText('access.log')).closest('tr') as HTMLElement;
    expect(within(fine).queryByRole('button', { name: /again/ })).toBeNull();
    expect(fine).not.toHaveTextContent('version');
    // Nothing was asked of the server by showing the page.
    expect(server.sent.filter((s) => s.method === 'POST')).toHaveLength(0);

    await userEvent.setup().click(within(row).getByRole('button', { name: 'Parse site.log again' }));
    await vi.waitFor(() => {
      expect(server.calls('POST /api/v1/cases/7/files/21/reparse')).toHaveLength(1);
    });
    // One request, with the version of the file the page showed and nothing else: no setting is sent.
    const sent = server.calls('POST /api/v1/cases/7/files/21/reparse')[0];
    expect(sent?.headers['If-Match']).toBe('"2"');
    expect(sent?.body).toBeUndefined();
    expect(server.sent.filter((s) => s.method !== 'GET')).toHaveLength(1);
  });

  it('offers a new parse of a file an older version parsed well, and says why the server refused one', async () => {
    const older = fileRecord({ parsed_by: { source: 'nginx', version: 2, current_version: 3 }, flags: ['parser_outdated'] });
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard({ files: { total: 1, arrived: 1, bytes_arrived: 2048, by_state: { parsed: 1 }, by_kind: { log: 1 }, rows: 36, rejects: 2, flags: { parser_outdated: 1 } } }) },
      [`GET ${FILES}`]: { status: 200, body: { files: [older], next_after: null } },
      'POST /api/v1/cases/7/files/11/reparse': problem(409, 'conflict', 'file 11: job 40 of it is queued; a second parse is not queued beside it'),
    });
    const row = (await screen.findByText('access.log')).closest('tr') as HTMLElement;
    // Still parsed, with its tick: the flag says what wrote the rows, not that they are wrong.
    expect(row.querySelector(TICK)).not.toBeNull();
    expect(row).toHaveTextContent('Parsed by version 2 of nginx, which is now at version 3.');
    expect(within(row).getAllByText('older parser version').length).toBeGreaterThan(0);
    // The count is among the things to look at.
    expect(screen.getByText('older parser version 1')).toBeInTheDocument();
    await userEvent.setup().click(within(row).getByRole('button', { name: 'Parse access.log again' }));
    expect(await within(row).findByText('file 11: job 40 of it is queued; a second parse is not queued beside it')).toBeInTheDocument();
  });

  it('tells a read-only member which version parsed a file and offers no new parse', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: withRole('ro') },
      [`GET ${FILES}`]: { status: 200, body: { files: [site({ parsed_by: { source: 'nginx', version: 2, current_version: 3 }, flags: ['undated', 'not_understood', 'parser_outdated'] }), site({ id: 22, original_name: 'before.log', parsed_by: null })], next_after: null } },
    });
    const row = (await screen.findByText('site.log')).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('Parsed by version 2 of nginx, which is now at version 3.');
    expect(within(row).queryByRole('button', { name: /again/ })).toBeNull();
    const before = (await screen.findByText('before.log')).closest('tr') as HTMLElement;
    expect(before).toHaveTextContent('Which version of nginx parsed this file was not recorded.');
    expect(within(before).queryByRole('button', { name: /again/ })).toBeNull();
  });

  it('keeps the file as it is shown while the parse a person asked for waits', async () => {
    open({
      'GET /api/v1/cases/7/dashboard': { status: 200, body: dashboard() },
      [`GET ${FILES}`]: { status: 200, body: { files: [site({ reparse: { job_id: 40, state: 'queued', kind: 'reparse' }, parsed_by: { source: 'nginx', version: 2, current_version: 3 }, flags: ['undated', 'not_understood', 'parser_outdated'] })], next_after: null } },
    });
    const row = (await screen.findByText('site.log')).closest('tr') as HTMLElement;
    expect(row).toHaveTextContent('Not understood: nginx could read none of the lines');
    expect(row).toHaveTextContent('reparse queued');
    // A parse waits already: the rows are still the older version's, and there is nothing to start.
    expect(row).toHaveTextContent('Parsed by version 2 of nginx');
    expect(within(row).queryByRole('button', { name: 'Parse site.log again' })).toBeNull();
  });
});
