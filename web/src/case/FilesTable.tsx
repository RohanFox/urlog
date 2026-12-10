import { useState } from 'react';
import { Link } from 'react-router';
import type { DashboardJobResponse, FileResponse, JobResponse } from '../api/schema.gen';
import { bytes, number, percent } from '../app/format';
import { END_OF_TIME, format, UNDATED } from '../search/urlState';
import { Button, Tag } from '../ui/controls';
import { Icon } from '../ui/Icon';
import { flagName, formatReason } from './flags';
import './case.css';

/** States in which something went wrong with the file itself and a person should read why. */
const TROUBLE = new Set<FileResponse['state']>(['failed', 'quarantined', 'unreadable']);

const STATE_TEXT: Record<FileResponse['state'], string> = {
  received: 'Received, waiting to be parsed',
  parsed: 'Parsed',
  failed: 'Parse failed',
  quarantined: 'Quarantined',
  artifact: 'Kept, not a log',
  archived: 'Archived',
  expanded: 'Archive, expanded',
  unreadable: 'Unreadable',
};

function Hash({ value, name }: { value: string; name: string }) {
  const [copied, setCopied] = useState(false);
  return (
    <span className="hash">
      <span className="mono muted hash-short" title={value}>
        {value.slice(0, 10)}…{value.slice(-4)}
      </span>
      <span className="mono muted hash-full">{value}</span>
      <Button
        small
        kind="ghost"
        aria-label={`Copy the whole SHA-256 of ${name}`}
        onClick={() => {
          void navigator.clipboard.writeText(value).then(() => {
            setCopied(true);
            window.setTimeout(() => {
              setCopied(false);
            }, 2000);
          });
        }}
      >
        <Icon name={copied ? 'check' : 'copy'} />
      </Button>
      <span className="sr-only" role="status">
        {copied ? 'Copied' : ''}
      </span>
    </span>
  );
}

/** A share in whole percent, rounded down: 99.6 % rejected is not "100 %". A part that rounds to nothing is "under 1 %". */
function share(part: number, whole: number): string {
  const floor = whole <= 0 ? 0 : Math.floor((part * 100) / whole);
  return floor === 0 && part > 0 ? 'under 1 %' : `${floor} %`;
}

/** The reasons of a parse's rejects with their counts, the most frequent first, as the server lists them. */
function reasons(file: FileResponse): string {
  const list = file.reject_reasons ?? [];
  return list.length === 0 ? '' : ` (${list.map((r) => `${r.reason}: ${number(r.rows)}`).join(', ')})`;
}

/**
 * Which time a row carries when none was read from its line. The server keeps the time of the stored file:
 * for an upload through this interface that is when it was uploaded, for a member of an archive and for a
 * file read from a disk it is the modification time the file came with.
 */
function fileTimeName(file: FileResponse): string {
  return file.source === 'web' && file.parent_file_id === null ? 'the time the file was uploaded' : 'the modification time the file came with';
}

/**
 * The search for the lines of a file its source rejected. A rejected line carries the time read from it, or
 * none, so the range runs from the events without a usable time to the end.
 */
function rejectedLines(caseId: number, file: FileResponse): string {
  return `/cases/${caseId}/search${format({ q: `file.id=${file.id} reject_reason=*`, from: UNDATED.from, to: END_OF_TIME, tz: undefined, cols: [], sel: undefined })}`;
}

/**
 * True when no rejected line of the committed parse carries a time: a parse made before rejected lines were
 * dated, or one whose rejected lines hold no time. Told from the counts, which every parse has.
 */
function rejectsUndated(file: FileResponse): boolean {
  return file.rejects > 0 && file.span.undated_events >= file.rejects;
}

/** The flags of a committed parse that make a new parse of the file, as it is set, worth looking at. */
const PARSE_AGAIN = ['parser_outdated', 'not_understood', 'rejects_high'];

/**
 * What stands beside a parsed file that carries one of those flags, when a new parse as the file is set could
 * write other rows: an older version of the source wrote them, or none is recorded (a parse committed before
 * the version was kept, of which nothing says how old it is). Everyone reads which it is, and a read-write
 * member of a case that takes changes also gets the button. A parse by this version of the source would write
 * the same rows again, so such a file is offered nothing here: what helps it is another way to read it, which
 * the row offers beside this. Nothing parses a file again by itself, and a file with a parse waiting is offered
 * no second one.
 */
function ParseAgain({ file, reparse }: { file: FileResponse; reparse: Reparse | undefined }) {
  if (file.state !== 'parsed' || !file.flags.some((flag) => PARSE_AGAIN.includes(flag))) {
    return null;
  }
  const by = file.parsed_by;
  const outdated = file.flags.includes('parser_outdated') && by !== null;
  if (!outdated && by !== null) {
    return null;
  }
  const offered = reparse !== undefined && file.reparse === null;
  return (
    <span className="file-reason file-offers">
      {outdated ? (
        <span>
          Parsed by version {by.version} of <span className="mono">{by.source}</span>, which is now at version {by.current_version}.
        </span>
      ) : by === null ? (
        <span>
          Which version of <span className="mono">{file.effective.source}</span> parsed this file was not recorded.
        </span>
      ) : null}
      {offered ? (
        <>
          <Button small busy={reparse.pending === file.id} disabled={reparse.pending !== undefined} aria-label={`Parse ${file.original_name} again`} onClick={() => { reparse.run(file); }}>
            Parse again
          </Button>
          {reparse.failed?.id === file.id ? <span className="err-text"> {reparse.failed.reason}</span> : null}
        </>
      ) : null}
    </span>
  );
}

/**
 * What stands beside a parsed file whose zone is an offset an earlier version read as a number of days (`+2` as
 * two days). The mark follows the stored text, so it says the times may be wrong: a file parsed since is read
 * rightly and keeps the mark, and a source whose lines carry their own offset has only its rejected lines
 * affected. Setting the zone again parses the file and clears the mark. The page has no control for the zone,
 * so the sentence names where it is set: on the file where the text is its own, else on its host or the file.
 */
function ZoneMisread({ file }: { file: FileResponse }) {
  if (!file.flags.includes('zone_misread')) {
    return null;
  }
  return (
    <span className="file-reason warn-text">
      Its zone offset was stored in a form an earlier version read as days, so times of this file may be wrong. To clear this, set the zone again through the API, written in full like <span className="mono">+02:00</span>, on {file.timezone === null ? 'its host or on this file' : 'this file'}: that parses it again.
    </span>
  );
}

/**
 * What a committed parse says about how well the file was read, when it says anything: the source understood
 * few of its lines, it rejected many, or the rows carry the file's time and none of their own. The file is
 * parsed all the same, and this stands where the tick would.
 */
function Quality({ caseId, file, override, reparse, sources }: { caseId: number; file: FileResponse; override: Override | undefined; reparse: Reparse | undefined; sources: readonly string[] }) {
  const notUnderstood = file.flags.includes('not_understood');
  const rejectsHigh = file.flags.includes('rejects_high');
  const fromFile = file.flags.includes('time_from_file');
  const source = file.effective.source;
  return (
    <span className={notUnderstood ? 'file-state err-text' : 'file-state warn-text'}>
      <Icon name={notUnderstood ? 'alert' : 'info'} />
      <span className="file-quality">
        {notUnderstood ? (
          <>
            Not understood: <span className="mono">{source}</span> could read {file.rejects >= file.rows ? 'none' : share(file.rows - file.rejects, file.rows)} of the lines{reasons(file)}. {rejectsUndated(file) ? 'They are kept as plain lines without a time.' : 'They are kept as plain lines, each with the time read from it where it has one.'}
          </>
        ) : rejectsHigh ? (
          <>
            Parsed, {share(file.rejects, file.rows)} of lines not understood{reasons(file)}
          </>
        ) : (
          'Parsed'
        )}
        {fromFile ? (
          <span className="file-reason">
            No time was read from {share(file.time_from_file_rows ?? 0, file.rows)} of its lines: those rows carry {fileTimeName(file)}
          </span>
        ) : null}
        <span className="file-reason file-offers">
          {notUnderstood || rejectsHigh ? <Link to={rejectedLines(caseId, file)}>Show the rejected lines</Link> : null}
          {override === undefined ? null : <Offers file={file} override={override} sources={sources} asText={(notUnderstood || rejectsHigh) && source !== 'generic'} />}
        </span>
        <ZoneMisread file={file} />
        <ParseAgain file={file} reparse={reparse} />
        {file.reparse === null ? null : <span className="sub"> · {file.reparse.kind} {file.reparse.state}</span>}
      </span>
    </span>
  );
}

/** What a read-write member can do about such a file: each is an override, recorded, and parses the file again. */
function Offers({ file, override, sources, asText }: { file: FileResponse; override: Override; sources: readonly string[]; asText: boolean }) {
  const others = sources.filter((s) => s !== file.effective.source && !(asText && s === 'generic'));
  const [chosen, setChosen] = useState('');
  const busy = override.pending !== undefined;
  return (
    <>
      {asText ? (
        <Button small busy={override.pending === file.id} disabled={busy} aria-label={`Parse ${file.original_name} as text`} onClick={() => { override.run(file, 'generic'); }}>
          Parse as text
        </Button>
      ) : null}
      {others.length === 0 ? null : (
        <>
          <select
            className="input"
            aria-label={`Another source for ${file.original_name}`}
            value={chosen}
            disabled={busy}
            onChange={(event) => {
              setChosen(event.target.value);
            }}
          >
            <option value="">Choose another source</option>
            {others.map((s) => (
              <option key={s} value={s}>
                {s}
              </option>
            ))}
          </select>
          {chosen === '' ? null : (
            <Button small busy={override.pending === file.id} disabled={busy} aria-label={`Parse ${file.original_name} as ${chosen}`} onClick={() => { override.run(file, chosen); }}>
              Parse as {chosen}
            </Button>
          )}
        </>
      )}
      {override.failed?.id === file.id ? <span className="err-text"> {override.failed.reason}</span> : null}
    </>
  );
}

const QUALITY = ['not_understood', 'rejects_high', 'time_from_file'];

function State({ caseId, file, running, failed, override, reparse, sources }: { caseId: number; file: FileResponse; running: DashboardJobResponse | undefined; failed: JobResponse | undefined; override: Override | undefined; reparse: Reparse | undefined; sources: readonly string[] }) {
  if (running !== undefined) {
    const share = percent(running.bytes_read, running.bytes_total);
    return (
      <span className="file-state">
        <progress className="meter" value={share} max={100} aria-label={`${file.original_name}, parsed`} />
        <span className="num">
          {share}% · {number(running.rows)} rows
        </span>
      </span>
    );
  }
  if (file.state === 'parsed' && file.flags.some((flag) => QUALITY.includes(flag))) {
    return <Quality caseId={caseId} file={file} override={override} reparse={reparse} sources={sources} />;
  }
  const trouble = TROUBLE.has(file.state);
  return (
    <span className={trouble ? 'file-state err-text' : 'file-state'}>
      {trouble ? <Icon name="alert" /> : file.state === 'parsed' ? <Icon name="check" /> : null}
      <span>
        {STATE_TEXT[file.state]}
        {file.state === 'failed' && failed?.message != null ? <span className="file-reason">{failed.message}</span> : null}
        {file.state === 'artifact' ? (
          <>
            <span className="file-reason">{formatReason(file.detection.format)}</span>
            {override === undefined ? null : (
              <span className="file-reason">
                <Button small busy={override.pending === file.id} disabled={override.pending !== undefined} aria-label={`Parse ${file.original_name} as text`} onClick={() => { override.run(file, 'generic'); }}>
                  Parse as text
                </Button>
                {override.failed?.id === file.id ? <span className="err-text"> {override.failed.reason}</span> : null}
              </span>
            )}
          </>
        ) : null}
        <ZoneMisread file={file} />
        <ParseAgain file={file} reparse={reparse} />
        {file.reparse === null ? null : <span className="sub"> · {file.reparse.kind} {file.reparse.state}</span>}
      </span>
    </span>
  );
}

/** A file's flags. They stand in their own column, and under the file's name where that column is left out. */
function Flags({ flags }: { flags: FileResponse['flags'] }) {
  return (
    <span className="file-flags">
      {flags.map((flag) => (
        <Tag key={flag}>{flagName(flag)}</Tag>
      ))}
    </span>
  );
}

/**
 * The action that names a source for a file: "this is text" for a file kept as "not a log", or another source
 * for a file its own did not understand. One call, a person's decision.
 */
export interface Override {
  run: (file: FileResponse, source: string) => void;
  /** The file whose request is on its way. */
  pending: number | undefined;
  failed: { id: number; reason: string } | undefined;
}

/** The action that parses a file again as it is set: no setting of the file changes. One call, a person's decision. */
export interface Reparse {
  run: (file: FileResponse) => void;
  /** The file whose request is on its way. */
  pending: number | undefined;
  failed: { id: number; reason: string } | undefined;
}

interface Props {
  caseId: number;
  /** Absent for a reader who may not change the case, and for a case that takes no changes. */
  override?: Override | undefined;
  /** Absent when `override` is. */
  reparse?: Reparse | undefined;
  /** The sources an override may name. */
  sources: readonly string[];
  files: readonly FileResponse[];
  /** The jobs that run, by file. */
  running: ReadonlyMap<number, DashboardJobResponse>;
  /** The newest failed job of a file, for its reason. */
  failed: ReadonlyMap<number, JobResponse>;
}

/** The evidence files of a case, in the order they were recorded. */
export function FilesTable({ caseId, files, running, failed, override, reparse, sources }: Props) {
  return (
    <div className="table-wrap">
      <table className="table files-table">
        <thead>
          <tr>
            <th className="c-name">File</th>
            <th className="fit">Host</th>
            <th className="fit">Format</th>
            <th className="fit right">Size</th>
            <th className="fit">SHA-256 at intake</th>
            <th className="fit">State</th>
            <th className="fit right">Rows</th>
            <th className="fit right">Rejected</th>
            <th className="c-flags">Flags</th>
          </tr>
        </thead>
        <tbody>
          {files.map((file) => (
            <tr key={file.id} className={TROUBLE.has(file.state) || file.flags.includes('not_understood') ? 'row-err' : file.flags.length > 0 ? 'row-warn' : undefined}>
              <td className="file-name c-name">
                <span className="mono ellipsis cut" title={file.archive_path ?? file.original_name}>
                  {file.archive_path ?? file.original_name}
                </span>
                <Flags flags={file.flags} />
              </td>
              <td className="fit">
                {file.host === null ? (
                  <span className="muted">none</span>
                ) : (
                  <>
                    <span className="mono">{file.host.name}</span> {file.host.inferred ? <Tag>inferred</Tag> : null}
                  </>
                )}
              </td>
              <td className="fit">
                {file.effective.source !== '' ? file.effective.source : <span className="muted">{file.detection.kind ?? 'not detected'}</span>}
                {file.detection.layout === null ? '' : ` ${file.detection.layout}`}
                {file.detection.confidence === null ? null : <span className="muted num"> {Math.round(file.detection.confidence * 100)}%</span>}
                {file.detection.band === 'probable' ? <> <Tag>probable</Tag></> : null}
                {file.override === null ? null : <> <Tag>override</Tag></>}
              </td>
              <td className="fit right num">{bytes(file.size)}</td>
              <td className="fit">
                <Hash value={file.sha256} name={file.original_name} />
              </td>
              <td className="fit">
                <State caseId={caseId} file={file} running={running.get(file.id)} failed={failed.get(file.id)} override={override} reparse={reparse} sources={sources} />
              </td>
              <td className="fit right num">{number(file.rows)}</td>
              <td className="fit right num">{number(file.rejects)}</td>
              <td className="c-flags">
                <Flags flags={file.flags} />
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
