# ADR index

One file per decision: `NNNN-title.md` with Context, Options, Decision, Consequences.

- 0001-case-isolation.md: per-case isolation measured on 26.8: `events_v` as SQL SECURITY DEFINER on the per-request setting, grants on views only, the raw-SQL gate mandatory on both paths because an inline `SETTINGS` overrides the request parameter; row-policy fallback measured and not taken
- 0002-clickhouse-driver.md: driver and wire protocol: `ClickHouse.Client` was wrong; `ClickHouse.Driver` TCP client chosen, limitation on custom settings recorded
- 0003-query-transport.md: HTTP client for the query path (per-request `SQL_allowed_cases`), TCP client for inserts; session `SET` rejected; the isolation tests cover (a) gate rejects user SETTINGS, (b) inline SETTINGS overrides the parameter when the gate is bypassed
- 0004-native-protocol-client.md: the insert data plane is a native-protocol client of our own (`src/Core/Ingest/Native`), fed straight from `EventBatch`; the driver's TCP client stays for the control plane
- 0005-fallback-timestamp-in-core.md: the fallback timestamp finder moves into core and dates rejected records; the regex rule keeps its substance; one regex instance per concurrent caller; a previous time is carried only in a file read in order
- 0006-pinned-zone-data.md: the zone data is one file in the repository (IANA 2025c, from the NodaTime 3.2.3 package), held by size, hash and release; a new zone is UTC, a fixed offset or an id of that file which the event store and the system know; a Windows zone name is refused with the id to use; a parse still reads the system's rules
