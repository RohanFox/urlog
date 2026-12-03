# ADR 0005: The fallback timestamp finder lives in core and dates rejected records

Status: accepted (2026-12-02).

## Context

A record a source cannot read is written by core (`ParseContext.Reject`) with `raw` = `message` = the bytes and
`extras['reject_reason']`. It had no `ts`. A search with a time range leaves such a row out, so an analyst who
works in a time window never meets it. One evidence file of 3.0 M access-log lines in a layout no built-in fits
was stored this way: every line carried a well-formed Common Log Format time and none could be found by time.

The `generic` source already reads the time of a line of unknown format: the leftmost of four shapes in the
first 256 bytes (ISO 8601, BSD syslog, Common Log Format, a Unix epoch). That finder is the one regex of the
parsers, a source-generated alternation run over a stack copy of the window, with no allocation per row. The
design record's rule is "Regex is permitted only in the `generic` fallback, which is outside the SLO."

Two facts of the code decide where the finder can live:

- `src/Sources` references `src/Core`. Core cannot call a type of the generic source.
- The finder calls the Common Log Format reader and the RFC 3164 reader, which sat in the nginx and syslog
  folders of `src/Sources`.

## Options

1. **Move the finder and the two readers into core.** The generic source and `Reject` call the same static
   method. Core holds the regex.
2. **An interface in core that the generic source implements.** The regex stays in `src/Sources/Generic`.
   Whoever builds a pipeline hands the implementation in: the job runner, `urlog ingest`, the benches and every
   test harness. A context built without it writes rejected rows with no time, so the same bytes give different
   rows by entry point, which the rule on deterministic parses forbids. Making the implementation mandatory puts
   a dependency on one source into every caller of core.
3. **Parse the file a second time as `generic` when most of it was rejected.** Costs a whole parse and changes
   what the rows of a file mean without a person deciding.
4. **Hand-written scanners for the four shapes in core, no regex.** A second implementation of the shapes the
   generic source reads. The two would drift, and a rejected line and a generic row of the same bytes could
   then carry different times.

## Decision

Option 1.

- `FallbackTimestamps` (the finder), `ClfTimestamp`, `Rfc3164Timestamp` and `YearTracker` are in
  `src/Core/Sources/Timestamps`, namespace `Urlog.Core.Sources`. The pattern and the four shapes are unchanged.
- The regex rule keeps its substance and changes its wording: a regex is permitted only in the fallback
  timestamp finder, which reads the time of a line no parser understood. That is every line of the `generic`
  source and every rejected record of another source. No tokeniser of a source uses a regex, the regex never
  runs on a record a parser accepted, and there is still one pattern in one place. Both uses are outside the
  throughput SLO.
- `Reject` reads the time of the record with the finder and writes it as `ts` with
  `extras['timestamp.source'] = 'reject'`. A shape without a zone takes `ParseContext.TimeZoneHint`. A BSD
  syslog time without a year takes `ParseContext.YearHint` as it stands.
- A rejected record with no readable time keeps the default `ts` and gets no `timestamp.source`, as before.
  The exception is a source whose file is read in order on one thread (`Stateful`, which the pipeline passes
  to the context as `InFileOrder`): there the record takes the time of the last rejected record before it
  that had one, with `extras['timestamp.source'] = 'previous'`.
- The first record of a chunk that continues a record cut by the chunk reader is the middle of a line. It is
  not searched, because a time inside it is not the line's.
- The reason stays in `extras['reject_reason']`, and the row is still counted as a reject under that reason.
- No two callers share a regex instance. A `Regex` keeps one runner, and a second caller that arrives while it
  is out gets a new one: 320 B per call, measured with 8 threads on one source-generated instance, where one
  thread allocates nothing. An unordered source rejects on all its parser threads at once, so that would have
  been an allocation per rejected row. `Reject` therefore has a source-generated instance of its own that serves
  one caller at a time, and a caller that arrives while it is taken uses an instance of the same pattern
  compiled at run time, from a pool that makes one per concurrent caller and keeps it. Measured with 8 threads:
  0 B per call and 3,573 MB/s, against 530 MB/s for a lock around one instance. The generic source reads a file
  in order on one thread and calls its own source-generated instance with no check, as it did before the move.
  The loop that walks the matches is written out twice, once for each of the two callers. One body for both,
  with the regex and the source of the year handed in, measured 2.8 % slower on the generic source. A test
  runs the in-order finder, the one for rejects and a compiled instance over the same lines (every shape, lines
  without a time, a time past the window) and fails when two of them differ.

The time of a rejected row is a function of the record, the zone hint and the year hint, and in a file read
in order also of the rejected records before it. It never depends on the clock, on the thread that parsed the
chunk, on the order in which chunks were parsed or on where the file was cut into chunks.

Carrying the previous time inside a chunk for every source was considered and not taken. Chunks of an
unordered source are cut by `PipelineOptions.ChunkBytes`, which differs between a default box and a small one,
so the same file would give different rows on the two. "The same input produces the same rows" (design record, Throughput)
decides against it. An unordered source loses little: its rejected records without a time stay undated, as
they were.

What `Reject` does not do:

- It does not track the year across records. An unordered source parses its chunks on several threads in any
  order, so a tracker that outlives a chunk would make the year depend on scheduling. A file of BSD syslog
  lines that crosses a new year gets the hint's year on its rejected lines after the change.
- It does not carry the time of an accepted row to a rejected one. The context sees a row a source writes
  only as calls on the batch, and reading them back would put work on the accepted path.

## Consequences

- The accepted path of every source is untouched: `TokeniseNginx` 920.8 ms against 928.9 ms before and
  `TokeniseSyslog` 765.5 ms against 765.3 ms (means of three alternating runs), both at 0 B per row.
- The cost is on the reject path. A 1 GiB access-log fixture in which every line is rejected parses at
  467 MB/s and 2.07 M rows/s on one core with 0 B per row (`TokeniseRejected`). The entry is reported and
  ungated, like `TokeniseGeneric`.
- The generic source is where it was: `TokeniseGeneric` 1.487 s against 1.498 s before (means of the same
  three runs), 0 B per row.
- The `ts` of a rejected row is a best-effort reading. `timestamp.source` says so on every such row, and a
  search can leave them out or select them with it.
- Rows change for every file that has rejected records, once it is parsed again. Nothing parses a file again
  by itself. The sources that reject (`nginx`, `syslog`) move to version 3 and 2. Recording the version a file
  was parsed with, and a way for a person to start a new parse of a file as it is set, are separate work.
- Core contains a regex. It is in one file, and the rule above names it.
