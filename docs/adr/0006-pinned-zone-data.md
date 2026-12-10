# ADR 0006: One pinned release of the zone data, and one rule for a new zone

Status: accepted (2026-12-10).

## Context

A zone given for a host or a file is stored, read at every parse of the files it reaches, and can be sent to the
event store to cut a search into days. Which texts were a zone was decided by the box: an id was valid when the
system's own zone data knew it, or when the table of ids inside the NodaTime package named a Windows zone for
it. So the same id passed on one system and failed on another (a Windows zone name passed on Windows only, an
id newer than a Linux system's zone package failed there), and nothing in the repository fixed which release of
the zone data the project reads. The NodaTime version is the one the ClickHouse driver brings in, so a driver
upgrade could move the table of ids unseen.

The times of a file whose lines carry no zone are converted with the rules of its zone. Those rules must be the
same on every system and must change only when somebody decides so, because a change of a rule changes rows.

## Options

1. **The zone data inside the NodaTime package.** The same on Windows and Linux. It moves with the package
   version, which a dependency upgrade moves.
2. **The system's zone data.** Nothing to carry. The rows depend on the box: on the development system (Windows)
   142 of the 597 zone ids give, in some week between 2000 and 2030, another offset than release 2025c of the
   IANA database gives. A system update moves it.
3. **A zone data file in the repository.** The same on every system, and it moves by a commit that replaces the
   file. One binary file of 131 KB and its notices.

## Decision

Option 3.

- `src/Core/Zones/tzdb.nzd` is release 2025c of the IANA Time Zone Database in the NodaZoneData format, with the
  Unicode CLDR table of Windows zone names. It is the resource `NodaTime.TimeZones.Tzdb.nzd` of the NuGet package
  NodaTime 3.2.3, copied byte for byte: 130,999 bytes, SHA-256
  `394055f2d2f598d45ce46c0603ae3d51abd8223bee1b5a2f1495d2107bb931ba`. The NodaTime project publishes its zone data
  files at `https://nodatime.org/tzdb/` too; that site gives no size and no checksum, so the package is the
  origin on record. The file is carried inside the core assembly and read with
  `TzdbDateTimeZoneSource.FromStream` (`ZoneData` in `src/Core`). `THIRD-PARTY-NOTICES.txt` names its contents
  and their terms.
- Tests hold the file's size, its SHA-256 and its release. A second hash covers the rules read from it: for every
  zone the offset at the start of 1970, every change of the offset before 2100 with its instant, and the
  standard offset at 2100, in one fixed byte form (`ZoneData.Rules`). That hash moves when the file changes a
  rule and also when the code that reads the file reads it differently. No code reads the package's own copy
  of the data; a test fails on such a line.
- A new zone is `UTC`, a fixed offset in one of the accepted forms, or a zone id of the file, by its present
  or an older name. An id is compared as written.
- The event store has zone data of its own. An id of the file that the pinned server does not list could be
  stored and then not be used to cut a search into days, so such ids are a list in the code
  (`ZoneData.MissingInStore`) and a new zone under one of them is refused. A test asks the pinned server for
  `system.time_zones` and fails when the difference is anything but that list. For release 2025c against
  ClickHouse 26.8.36.3 the list is empty: the server lists all 597 ids and one name more.
- A Windows zone name is refused on every system, with the id to write: "'W. Europe Standard Time' is a Windows
  zone name; use Europe/Berlin".
- A parse reads the rules of a stored zone from the system, as it did. So a new zone id must also be one this
  system has rules for, and no zone is accepted that would fail the parse of its files. A zone stored earlier
  is not checked again: it is read as it was, and a record sent back with its stored zone unchanged is taken.

## Consequences

- The set of zone ids the project knows is the same on Windows and Linux and does not move with a package or a
  system update. Which of them a system accepts as a new zone still depends on the system, which must have rules
  for the id, for as long as a parse reads the system's rules.
- Replacing the file is a change with its own review: the tests name the new size, hash and release, and the
  hash over the rules says whether any rule moved. Which parsed files a moved rule reaches has to be answered
  by that change.
- A text that only one system took (a Windows zone name on Windows, a name only a Linux system's zone database
  has) is refused as a new zone. Stored ones stay readable.
- The rules a parse applies are still the system's. On Windows they are coarser for past years than the file's.
  Reading them from the file is a separate decision, because it changes rows.
- The display zone of a search is resolved as before, through the system; it is not checked against the file.
