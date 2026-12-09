# fixtures/detection/iis

Synthetic IIS logs in the W3C extended format: both default field lists, a header repeated by a service start, a
field list that changes inside the file, custom fields, a layout without `date`, CRLF and LF, a BOM, UTF-16, three
compressions and an HTTPERR log. A file cut at the top is `probable` when a header stands near its end and goes to
`generic` when none is left. Two files carry `#Fields:` and are not taken: a firewall log, whose header says its
times are local, and a message tracking log, whose values are separated by commas.

`expected.tsv` holds what the detector must report for each file. The files are written by
`tests/Sources.Tests/Detection/FixtureWriter.cs`; change that file and write again, never a fixture by hand.
