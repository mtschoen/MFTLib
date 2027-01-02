# Volume accuracy check

`VolumeAccuracy.exe DRIVE` (the `VolumeAccuracy` developer tool, built beside `Benchmark`) compares what MFTLib reads from a real NTFS volume with an independent
directory walk of the same volume, so a scan that drops, misplaces or mis-sizes entries shows up as a count instead
of a consumer report that looks wrong (issue 1000).
Passing it on drive E gates the 0.3 release (owner ruling 2026-12-03).

## Running it

The check reads the live MFT, so it needs elevation and an attended desktop ([elevation](elevation.md)). Build
Release, then run the executable from a terminal:

```powershell
.\VolumeAccuracy\bin\x64\Release\net10.0\VolumeAccuracy.exe E --report $env:TEMP\mftlib-accuracy-E.txt
```

- `--include-freed` includes freed records in the MFT scan; the comparison still uses only live rows.
- `--examples N` keeps up to N example lines per class (default 5).
- `--report PATH` also writes the report to PATH. Choose a path outside the repository: the result is counts and a
  few examples, and no raw listing is ever committed.
- `--compare-last-write` also compares last-write times (off by default).

`DRIVE` takes a drive letter with an optional colon and optional trailing slash or backslash.

An elevated run writes its console output to `output.log` beside the executable, as Direct's local-volume verbs do. With `MFTLIB_SAMPLE_UNATTENDED=1` an unelevated Windows run
refuses with exit 1 and no prompt ([elevation](elevation.md)). The exit
code is 0 when no unexplained class has a count, 3 when one does, 2 for a command-line error and 1 for a failure.
A run that relaunched itself elevated returns 1 from the unelevated parent whenever the elevated run returned
nonzero; read the report for the verdict.

## What it compares

Both passes list one row per non-DOS name, including each hard link in its own directory.

1. MFTLib pass: the tool opens a `CacheMode.Disabled`, `MftOnly` index of the volume and reads every live row's path,
   directory flag, size (when known), record number and last-write time (when known).
2. Walk pass: a recursive listing through `FileSystemEnumerable` from the index's root directory, with
   `AttributesToSkip = 0` (hidden and system entries are listed). Failing to list the root directory itself fails the
   run; below the root, the walk never descends into a reparse point and records each child directory it cannot list,
   with the error, instead of skipping it.
3. Comparison: paths are keyed by their full text without a trailing separator, case-insensitive ordinal on Windows.
   A pair is compared by directory flag and, for files, by logical size: the end-of-file size, which is what both the
   unnamed `$DATA` size MFTLib reads and the directory listing report. Allocated size differs by cluster rounding,
   compression and sparseness, so it is not compared.
4. Restat: differences are looked at again, once per path, by opening the path itself (attributes only, without
   following a reparse point) and reading its kind, size and times from the handle. The path counts as absent only
   when the file system says it is not found; a path that cannot be queried is "unreadable", which explains nothing.

Windows trims a trailing space or dot from names in an ordinary path, so a directory `leaf ` would be read as its
sibling `leaf`. The walk and the restat both use the extended-length form (`\\?\`), which reads every name as it is
on disk.

The run starts its clock before the MFTLib pass. Anything whose creation, last-write or change time is at or after
that moment, and any walked path that disappeared, is volatile; so is a path only one pass listed whose parent
directory still exists and changed at or after that moment (a create, delete or rename moves the parent's change time).
For paths listed by both passes, this can explain a difference between observations, but a missing MFTLib file size
still counts as `mftlib-size-unknown`.

Four differences have a class of their own, each with evidence taken at the restat:

- `deleted-after-scan`: an MFTLib-only row whose path is absent, where the nearest directory above it that still exists
  changed at or after the start of the run. Removing the path, or any directory on the way to it, moves that change
  time. Absence alone is not enough: a row MFTLib invented in a directory nothing touched stays `mftlib-only`.
- `moved-after-scan`: heuristic for a walk-only entry below a directory, at any depth, whose timestamps are consistent
  with a rename or move during the run. A rename gives the directory a new change time, leaves its last-write time old,
  and writes the directory it now sits in; the descendants keep all their times. The rule checks only that timestamp
  pattern (an ancestor with latest observed creation, write or change time at or after the start of the run, a last
  write before it, and a parent written at or after it); it does not look up an old path or rename event, and the
  timestamp printed in examples is the ancestor's latest observed time, not a verified rename timestamp. An ancestor
  that only gained or lost a child gets a new last write, so it explains nothing below its direct children. The rows
  MFTLib read under the old path are `deleted-after-scan`.
- `size-changing`: heuristic for a size difference where the size now is neither the walk's nor MFTLib's (as happens
  for files such as registry hive logs that grow without moving their last-write time). Limit: three distinct sizes do
  not prove active writes: an incorrect MFTLib size on a file whose directory listing is also stale produces three
  different sizes and is classified here. When the size now equals the walk's, the row stays `size-mismatch`.
- `replaced-during-scan`: a second MFTLib row, under a different record number, for a path that changed at or after
  the start of the run or has since been deleted (by the same rule as above): the scan read the old and the new record
  of one name.

Some entries of a busy volume stay unexplained, and a reader has to judge them: `mftlib-detached-row` (the row has no
path to restat) and a repeated row whose path shows no change.

## Classes

Each distinct path gets a comparison outcome (`matched`, `ntfs-metafile`, `under-reparse-point`,
`under-inaccessible-directory`, `stale-directory-listing`, `volatile`, `deleted-after-scan`, `moved-after-scan`,
`size-changing`, `walk-only`, `mftlib-only`,
`mftlib-detached-row`, `size-mismatch`, `kind-mismatch`, `last-write-mismatch` or `mftlib-size-unknown`).
A path can count in both `mftlib-size-unknown` and `volatile` if a change explains another difference.
An unknown size still counts as one unexplained difference toward the verdict. In addition,
`reparse-point-not-descended` and `inaccessible-directory` report walk-coverage obstacles on directories that are also
compared as paths themselves, and `duplicate-path` and `replaced-during-scan` count extra occurrences of an
already-seen path, so the class counts can sum to more than the number of distinct paths. The report prints every class, its count and its standing, then the
examples.

| Class | Standing | Meaning |
| --- | --- | --- |
| `matched` | agreement | Both passes list the path with the same kind and size. |
| `ntfs-metafile` | explained | MFT records 0 to 15 (the metafiles and the root directory itself) and everything under `$Extend`; directory listings never show them. |
| `reparse-point-not-descended` | explained | A reparse-point directory the walk listed but did not enter (coverage obstacle; the directory path itself is still compared). |
| `under-reparse-point` | explained | An MFTLib-only row below such a directory. |
| `inaccessible-directory` | explained | A child directory the walk could not list, with the error; its contents are unverified (coverage obstacle; the directory path itself is still compared). |
| `under-inaccessible-directory` | explained | An MFTLib-only row below such a directory. |
| `stale-directory-listing` | explained | The listing's size or last write differs from MFTLib's, but the open file agrees with MFTLib: NTFS refreshes a directory entry lazily, and only for the link used. |
| `volatile` | explained | A change between the passes explains a difference other than an unknown MFTLib size (see above). |
| `deleted-after-scan` | explained | An MFTLib-only row, absent now, below a directory that changed during the run. |
| `moved-after-scan` | explained | A walk-only entry below a directory whose timestamps are consistent with a rename or move during the run (heuristic). |
| `size-changing` | explained | The size now differs from both the walk's and MFTLib's (heuristic; a stale listing plus an incorrect MFTLib size also yields three distinct sizes). |
| `replaced-during-scan` | explained | A second record for a path that changed or was deleted during the run. |
| `walk-only` | unexplained | The walk lists the path and MFTLib has no row for it. |
| `mftlib-only` | unexplained | MFTLib has a row for the path and the walk did not list it. |
| `mftlib-detached-row` | unexplained | An MFTLib row whose path does not start at the root (issue 998). |
| `size-mismatch` | unexplained | The open file's size differs from MFTLib's and matches the walk's (or cannot be read). |
| `kind-mismatch` | unexplained | One pass calls the path a directory and the other a file. |
| `last-write-mismatch` | unexplained | With `--compare-last-write`, the open file's last write differs from MFTLib's. |
| `mftlib-size-unknown` | unexplained | MFTLib reports a file without a known size at a path both passes list, even if it changed or disappeared. Directories have no size by design. |
| `duplicate-path` | unexplained | One pass produced the same path twice. |

Alternate data streams and 8.3 short names are not compared by construction: neither pass lists a stream as a path,
and both use a file's long name.

## Tests

The comparison is pure and runs over synthetic inputs in `AccuracyComparerTests`. `VolumeAccuracyHostTests` runs
the check end to end with no real volume: a scripted MFT source rooted at a temporary directory, the real walk and
restat of that directory and a fixed clock. Both run in the Windows and Linux coverage jobs.
`VolumeAccuracyMoveTests` renames a directory on NTFS between the scan and the walk (Windows only).
