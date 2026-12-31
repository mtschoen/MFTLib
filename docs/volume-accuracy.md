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
4. Restat: differences (and the walked MFT path of any hard-link candidate) are looked at again, once per path, by
   opening the path itself (attributes only, without following a reparse point) and reading its size, times, link count
   and file index from the handle.

The run starts its clock before the MFTLib pass. Anything whose creation, last-write or change time is at or after
that moment, and any walked path that disappeared, is volatile; so is a path only one pass listed whose parent
directory still exists and changed at or after that moment (a create, delete or rename moves the parent's change time).

## Classes

Each distinct path gets one comparison outcome (`matched`, `ntfs-metafile`, `hard-link-alias`, `under-reparse-point`,
`under-inaccessible-directory`, `stale-directory-listing`, `volatile`, `walk-only`, `mftlib-only`,
`mftlib-detached-row`, `size-mismatch`, `kind-mismatch`, `last-write-mismatch` or `mftlib-size-unknown`). In addition,
`reparse-point-not-descended` and `inaccessible-directory` report walk-coverage obstacles on directories that are also
compared as paths themselves, and `duplicate-path` counts extra occurrences of an already-seen path, so the class
counts do not sum to the number of distinct paths. The report prints every class, its count and its standing, then the
examples.

| Class | Standing | Meaning |
| --- | --- | --- |
| `matched` | agreement | Both passes list the path with the same kind and size. |
| `ntfs-metafile` | explained | MFT records 0 to 15 (the metafiles and the root directory itself) and everything under `$Extend`; directory listings never show them. |
| `hard-link-alias` | explained | A walk-only path whose open file has more than one link and whose record another walked path for that MFTLib row also restats to. This diagnostic deserves investigation even when the file identity agrees. |
| `reparse-point-not-descended` | explained | A reparse-point directory the walk listed but did not enter (coverage obstacle; the directory path itself is still compared). |
| `under-reparse-point` | explained | An MFTLib-only row below such a directory. |
| `inaccessible-directory` | explained | A child directory the walk could not list, with the error; its contents are unverified (coverage obstacle; the directory path itself is still compared). |
| `under-inaccessible-directory` | explained | An MFTLib-only row below such a directory. |
| `stale-directory-listing` | explained | The listing's size or last write differs from MFTLib's, but the open file agrees with MFTLib: NTFS refreshes a directory entry lazily, and only for the link used. |
| `volatile` | explained | The path changed between the passes (see above). |
| `walk-only` | unexplained | The walk lists the path and MFTLib has no row for it. |
| `mftlib-only` | unexplained | MFTLib has a row for the path and the walk did not list it. |
| `mftlib-detached-row` | unexplained | An MFTLib row whose path does not start at the root (issue 998). |
| `size-mismatch` | unexplained | The open file's size differs from MFTLib's. |
| `kind-mismatch` | unexplained | One pass calls the path a directory and the other a file. |
| `last-write-mismatch` | unexplained | With `--compare-last-write`, the open file's last write differs from MFTLib's. |
| `mftlib-size-unknown` | unexplained | MFTLib has no known size for a file both passes list. |
| `duplicate-path` | unexplained | One pass produced the same path twice. |

Alternate data streams and 8.3 short names are not compared by construction: neither pass lists a stream as a path,
and both use a file's long name.

## Tests

The comparison is pure and runs over synthetic inputs in `AccuracyComparerTests`. `VolumeAccuracyHostTests` runs
the check end to end with no real volume: a scripted MFT source rooted at a temporary directory, the real walk and
restat of that directory and a fixed clock. Both run in the Windows and Linux coverage jobs.
