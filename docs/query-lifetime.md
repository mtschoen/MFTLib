# Query and writer lifetime

- Index contracts:
    - **Where the code lives**: `FileIndex`'s query and inline-content members are one-line forwards, and their
      XML docs stay on them. `IndexQueries` holds the query bodies and the borrow admission
      (`BorrowCurrentSnapshot`, `BeginQuery`), `QueryScope` is one query's borrow and token, and
      `IndexInlineContent` holds the inline content read.
    - **Query lifetime**: the query operations (`Find`, `Search`, `Enumerate`, `EnumerateRows`, `RootEntry`,
      `FileEntry.Children`, and `FileIndexSet.SearchExactNames`) accept an optional CancellationToken and borrow only the mapping they read for the
      operation's duration. The borrow pins the lineage's current mapping (see Block lineage below), and the query
      reads rows, names and postings only through that pinned mapping, never through `RootBlock.Block`, so a
      replacement published mid-query cannot mix two mappings in one answer. Each FileIndex owns one view. Admission chooses its RootBlock under the scan's StateLock;
      Find borrows only when the path matches the view, RootEntry throws InvalidOperationException naming the root and
      RootState when no block is available, and the three row-query forms validate any Subtree against that handle.
      FileIndexSet borrows one member at a time: Find chooses the outermost available containing member without fallback
      on a miss; an anchored query uses the anchor's own member; an unscoped query visits only outermost available
      members in Indices order. Shared members still borrow through their own view. A directory view binds its row at
      admission, on the mapping the query pinned, and intersects its implicit subtree with any explicit anchor; that
      row is also RootEntry's answer and Find's descent anchor, and no query rereads the shared view binding. Closing one view waits for its own
      borrows only; another view's query can keep their shared mapping alive until last-detach teardown.
      Children borrows its handle's view and mapping. All of them observe cancellation before the first row and scans
      check at least every 4096 examined rows, including rejected rows: rows of the table for substring and glob queries that scan,
      posting entries and candidate rows for exact queries and for substring and glob queries that read the postings. RootEntry resolves one row directly. `ScanCheckpoint` and
      `RowScanCore` supply the shared cadence for `Search`, `SearchExactNames`, `Enumerate`, `EnumerateRows` and
      `Children`, and `PostingCandidates` shares `ScanCheckpoint` for posting gathers and each path segment of `Find`. A scan
      of the row table passes the record rows and then the used link rows ([link region](index-format.md#link-region)) on
      one borrow and one checkpoint, so the cadence carries across the boundary; the record count and the link row count
      are both captured when the scan starts. Children uses
      only its caller's token because a handle holds no index reference, so disposal waits for that listing.
      Row-backed `FileEntry` reads take no borrow and retain the per-access `IsReleased`
      check; `Root` and `RecordKey` are also release-checked. Each such read loads the lineage's current mapping
      once and makes its incarnation check and every column, name and parent read of that call on it. It takes
      no read scope either: an interlocked count around each read was measured on the consumer loop and not
      shipped, so a read can still race the unmapping by index disposal ("Shutdown order" below). What protects it from a watch growth is the
      `BlockMapping` it holds: `FileEntry.Read` is the one path from a handle to mapped memory, keeps the mapping in a
      local and ends with `GC.KeepAlive`, and a retired mapping is released only once nothing reaches it. A `BlockFile`,
      a span or a `ref` into a mapping keeps nothing mapped, so no unborrowed read returns one. `FileEntry.Open` and `OpenStream` (which
      lend the mapping's volume handle), `ReleaseResidentPages` and the background flush of a grown block hold their
      mapping the same way. Equality, hashing,
      `IsValid` and `IsDisposed` use stored identity/state and remain available after
      release. `ToString()` also remains safe and renders a disposed marker after
      release. Row-column getters access the mapped row; `Path` (and `ToString()`
      when formatting a live path) follows the parent chain for at most 16383 hops, the deepest path NTFS can name. A journal change whose chain cannot be rendered within that limit reports the bare file name instead of faulting the watch.
      A borrow takes ViewBorrows first and the pinned mapping's RootBlockRelease second, returning in reverse.
      DisposeAsync closes the view and cancels its linked queries and waits, then drains its own current/retired
      borrows. Last detach drains and unmaps the scan's blocks. A suspended `Enumerate` enumerator holds its borrow between yields, so
      disposal waits until it advances or is disposed, or, if abandoned, until garbage collection and finalization
      return the borrow. Dispose enumerators promptly; collection timing is not guaranteed. The 4096-row checkpoint
      bound applies to active scanning, not time spent suspended. Scanning on one thread while another
      disposes is therefore safe. The mapped block finalizer path
      is unaffected: a borrow holds its mapping, so a borrowed mapping is never collected.

    - **Shutdown order**: finish or stop every reader of an index's `FileEntry` values, then call `DisposeAsync`.
      Disposal waits for queries, enumerators, `Children` and the index's own event handlers, but not for a row-backed
      property read or a `ToString()`. After disposal, a release-checked property read throws `ObjectDisposedException` and
      `ToString()` returns `<disposed FileEntry>`, but either call still running when the last index sharing the scan
      unmaps it can end the process with an access violation, which no handler catches.
      Cancelling a reader is not enough: await its end. A rescan or a watch growth needs no such care, because the block
      it replaces stays mapped while a handle or read reaches it, until that last disposal unmaps it too. Why disposal
      does not wait: [ruling](api-decisions.md#disposal-does-not-wait-for-fileentry-property-reads).

    - **Handle lifetime**: a retained FileEntry holds its view's RootBlock, which reaches one lineage
      (`MappedBlock`) and its view's borrow counter. It retains no scan or other lineage. A rescan replaces every
      view's handle together and starts a new lineage; the retired lineage's mapping finalizers unmap once no
      handle or borrow reaches it. View closure invalidates that view's handles without unmapping storage another
      view uses. Last detach stops the watch, drains recovery and production, takes lifecycle then write gate,
      closes and drains every view's borrows, drains retired releases and every mapping of the current lineage, and releases the owner lock. The scan
      retains retired release states rather than RootBlock objects: retiring a lineage seals it and keeps the
      release state of each of its mappings.

    - **Block lineage**: a `MappedBlock` is a lineage, shared by every view's RootBlock of one scan. It keeps the
      `ProducerKind` and the journal's `ReportedCycles` and publishes one `BlockMapping` (a `BlockFile`, its
      `RootBlockRelease` and its finalizer) at a time as its volatile `Current`. `Replace` publishes a replacement
      mapping with one store, under the write gate of the caller, so every view moves together and handle equality,
      `WatchInstance.ArmedBlock` reference checks and event routing hold by lineage identity. A handle minted
      before a replacement stays equal to one minted after and reads the replacement. A borrow that races a
      replacement returns its count and pins the replacement. A query that pinned the retired mapping finishes on
      it and returns that mapping's rows. The lineage keeps the retired mapping's release state, not the mapping, so
      the retired mapping stays mapped, and its renamed-aside file (when its release has a scheduled delete) stays on
      disk, only while something holds it: a borrow, or an unborrowed read for the length of its call. The first
      garbage collection that finds neither lets the mapping's finalizer unmap it and delete the file while the index
      stays open. The collector cannot see mapped memory, so the caller of `Replace` calls `ReportRetiredMemory` once
      the write gate is free: it adds each retired mapping's length as memory pressure, which prompts that
      collection, and the mapping's release takes the same length back once. A file about to be deleted is never flushed
      first. Disposal does not wait for a collection: it drains the borrows of every mapping not released yet and
      unmaps it. A sealed lineage (retired by a rescan or handed to disposal) refuses a replacement with
      `ObjectDisposedException`. A rescan always creates a new lineage; a watch growth ([watch lifetime](watch-lifetime.md), "Growth") is the one caller of `Replace`.

    - **Row enumeration**: `FileIndex.EnumerateRows` takes a snapshot borrow when `foreach` begins
      (`GetEnumerator()`); `FileIndexSet.EnumerateRows` borrows its first member there and each later member as the
      scan reaches it, releasing the previous member's borrow first. `foreach` releases the active borrow on completion, `break`, an exception or cancellation.
      `IndexRow.Root` and retained handles' `FileEntry.Root` are `RootKey` values;
      `FileEntry.Root` equals `RecordKey.Root` and uses the same per-access release check.
      `FileIndex.RootEntry(CancellationToken = default)` returns the root `FileEntry` of that index.
      The token is observed before the first row and at least every 4096 examined rows (table rows, or
      for an exact name query posting entries and candidate rows), including rows rejected by the query. The result (`IndexRowEnumerable`), its enumerator (`IndexRowEnumerator`) and
      each `IndexRow` are ref structs: holding one across an `await`, capturing it in a lambda or storing
      it in a class or ordinary struct field does not compile. A row and its `Name` span are valid only
      until any copy of the enumerator advances or is disposed; use `ToEntry()` to retain a `FileEntry` handle.
      A caller that obtains an enumerator directly through `GetEnumerator()` must dispose it, including
      when scanning throws or `MoveNext` returns false. Copies of that enumerator share one borrow
      and one name-resource owner. Advancing one copy invalidates older copies; their `Current`
      and `MoveNext` throw `InvalidOperationException`. Use only the advancing copy for further
      iteration. Dispose once through any copy, including a stale copy, to return the active
      bitset and borrow. `Current` and `MoveNext` on every copy then throw
      `ObjectDisposedException` naming `IndexRowEnumerator` before accessing the scanner or mapped memory;
      repeated `Dispose` is harmless. Already exported rows and spans must obey their lifetime themselves.
      Index disposal cancels an active borrowed scan at its cancellation checkpoint, but does not return
      that borrow for it. A reachable undisposed enumerator can keep `DisposeAsync` waiting indefinitely.
      The internal borrow object has a finalizer that can eventually return an unreachable borrow;
      garbage collection and finalization timing are not guaranteed. Dispose promptly.
      Each `GetEnumerator` takes its own snapshot, even from copies of the enumerable.

      A snapshot borrow guarantees stable ownership of the mapped block it borrowed (one member at a time for a `FileIndexSet`), not frozen contents.
      Journal updates write row fields in place while a watch runs. Names are appended to an immutable
      pool, with name identifier and flags published together as one atomic descriptor word;
      Each successful `MoveNext` captures the name identifier from one descriptor read. The immutable entry is
      resolved only when `IndexRow.Name` is read, so metadata-only passes neither resolve nor widen names.
      A rename between advance and the first name read still returns the advance-time spelling. UTF-16 names
      borrow mapped text; ASCII names are widened once per row into the enumerator's reusable character buffer.
      That captured span keeps its text for its valid lifetime. Other `IndexRow` properties
      read the live row, and neither the whole row nor query filtering plus subsequent reads is atomic.
      A row can change between matching and consumption, and a scanner captures its row-count bound
      when it enters a root. Several passes can see different contents and different mappings.

      Name-filtered queries prepare matches while holding the same borrow: exact queries collect the
      identifiers of the matching entries from one hash chain and then gather the candidate rows of those
      identifiers from the posting regions, reading only the candidate rows and keeping a row only if one
      descriptor read still shows a matching identifier (a stale posting is skipped, and a row unchanged during the
      query is never missed); substring and glob queries scan the published name entries into a rented bitset, then gather
      and verify the candidate rows of the matching identifiers the same way when they are sparse, or scan rows. Identifiers appended after that entry pass, delta entries and rows beyond the counts captured at
      gather time do not match it. The entry pass checks cancellation before starting and every
      4096 name entries, and bitset and candidate-buffer ownership ends on query completion or enumerator disposal.
      A path segment of `Find` is one such exact query, so a lookup costs its depth times that segment's matches.
      The block's posting regions are read under the same borrow and the same per-access release check as the rows.

      `EnumerateRows` rejects null queries and undefined match modes at call time. Admission at
      `GetEnumerator` checks cancellation and index disposal; `MoveNext` checks cancellation during
      scanning and can reject an unresolved parent chain while applying a subtree restriction.

    - **Inline content read**: `FileIndex.ReadInlineContentAsync` borrows the current snapshot (`BorrowCurrentSnapshot`, which
      takes no directory-view admission, so a view whose directory moved still answers for the entries it minted) only
      long enough to map its entries: it checks each entry's root block against the borrowed one, decides a deleted or
      superseded entry (`Superseded`) and a directory (`NotInline`) from the pinned rows, and copies (record number,
      sequence number, input position) of each entry to read into a list the call owns. After the borrow is returned it
      sorts that list by record number and then input position, and splits it in one pass into the requests a reader
      is handed (record number, sequence number) and a separate position map aligned with them. A reader answers with
      the index of a request within the requests it was handed; only the position map turns that index into the
      caller's position, so duplicate entries stay separate requests. When any entry needs a record read, those decided answers are
      delivered only once the reader hands over its first answer, which follows its open and its source check (the
      full 64-bit volume serial read from the opened handle, which must equal the nonzero serial the block records,
      or the block's own dump file), so a source refused at its open or identity check before the first answer fails
      with no handler call. A direct or dump read checks once, before that answer; a broker read checks again for each
      chunk of record reads ([chunking](broker-lifetime.md#inline-content-protocol)), after the earlier chunks' answers were delivered, so a later chunk's refusal
      fails the call after those answers (and the decided ones). The chunks follow the sorted reads, so the answered
      prefix is a prefix of the reads in record order, not necessarily the first entries of the caller's list; a
      refusal at the first open still answers nothing. A record whose own read fails after the source opened is answered `Unreadable`, and
      those decided answers are delivered with it, even when every requested record fails;
      a call with nothing to read delivers them at once without opening the source. The same borrow captures the reader. A dump block owns the open file
      its rows were parsed from (`DumpInlineContentReader`, released with the block), and the borrow takes a lease
      on it, so the read goes through that same file whatever happened to the path since: a rename, a deletion or a
      replacement (even one that recycles the file's inode) never substitutes another file's bytes, a write into the
      scanned file itself is read as it is now, and only a successful rescan, which opens the path anew, moves reads
      to a new file. Another open or an unpublished rescan cannot change it. The lease keeps the file open until the
      read ends, after the block's release if a rescan or disposal released it meanwhile; each dump block holds one
      open file handle. Direct scans, broker scans and live reads all check the full volume serial on the handle
      supplying the records, so every MFT block at the current format version that a live direct or broker scan
      produced was scanned through a handle whose full serial matched its header, and a live read whose handle matches
      that header reads the volume the rows came from. A dump block opens no volume and records no serial; its
      provenance is the dump file it holds open.
      The borrow is returned before any I/O and before the requests are sorted, so a slow volume read never holds the
      mapping, a rescan never waits for it, and an entry whose block a rescan replaces after the call started is still
      answered. The call observes its token before it checks the entries, then every 4,096 entries while it checks
      them and, linked with index disposal, while it maps them under the borrow, so an already cancelled token reads
      no entry and a long entry list never delays a cancellation by a whole pass. The read itself observes cancellation before the first batch of 65,536 requests, every 4,096 answers,
      between native reads and inside one (the native control block; a broker-backed read closes its channel, and the broker cancels its own native read), and once more before any result is reported
      (`NotApplicable`, `Failed` or `Succeeded`), so a cancellation that the cadence skipped still ends the call; index
      disposal cancels it through the linked token: a cancellation observed before a result is reported throws
      `OperationCanceledException` instead of that result. A handler exception takes precedence: when the handler
      cancels the token and then throws, its own exception propagates. The handler holds no borrow and receives bytes copied into the read's
      own buffer, valid only during each call.
    - **By-id open and its volume handle**: `FileEntry.Open` and `OpenStream` on an MFT entry open the file or directory by its NTFS file reference
      against a directory handle on the block's root directory. Each `BlockFile` owns one such handle in its
      `VolumeReference`. Nothing is open until the block's first by-id open; every later open of any of the block's
      entries, from any thread, shares the handle. Opening one per file makes concurrent opens queue in the kernel on
      the one root directory. No lock is held across an open: racing first uses each open a handle, one is published
      and the losers close theirs. A handle is published only after its full 64-bit volume serial equals the serial
      the block records, so a failed open or a different volume publishes nothing and the next call tries again.
      The per-file sequence is the plain open, then the marked open when last access is to be preserved, and one
      serial read on the handle that is kept, which must also equal the block's serial, and one `FILE_STANDARD_INFO` read on it:
      a record that is delete-pending (deleted, with a handle still open on it, which POSIX delete leaves openable by
      id) is closed and reported as `FileNotFoundException`. A directory record is opened with backup semantics and
      `FILE_FLAG_OPEN_REPARSE_POINT`, so a junction opens as itself. A file symbolic link refuses the plain open as an
      invalid parameter, so after that error a file record is opened once more with `FILE_FLAG_OPEN_REPARSE_POINT`
      and kept only when the handle's reparse tag is `IO_REPARSE_TAG_SYMLINK`; every other record keeps the plain
      open's error, and reparse points that open plainly are never reopened. A walked path that is a file symbolic
      link opens the link itself on Windows and is refused with `IOException` on Linux and macOS. The marked handle replaces the
      plain one, which is closed without a read and so does not move last access; when the marker is refused the plain
      handle is kept. A plain open that fails ends the call with its error and no marked open is made: requesting
      `FILE_WRITE_ATTRIBUTES` on a file the process may not read costs far more than the plain refusal.
      When the file does not open through a handle an earlier call published, an error about the file (not found,
      access denied, sharing violation, or invalid parameter, which a stale file reference gives) is reported at once.
      For any other error the shared handle's serial is read again. While it still answers with the block's serial the
      error is the file's and is reported; otherwise the handle is dead, as after a dismount, and a newly opened and
      confirmed handle replaces it for one more try. A path that now leads to another volume is refused by the serial check.
      A refused file open throws the type an open by path throws: `UnauthorizedAccessException` for access denied,
      `FileNotFoundException` for not found and for invalid parameter (the open's own arguments cannot cause that one:
      an undefined `FileAccess` is rejected before the call, and the opener refuses an undefined `FileOptions` bit), and
      `IOException` carrying the HRESULT for every other error. A volume handle that does not open, or a serial that
      cannot be confirmed, is always `IOException`. `OpenStream` refuses a directory entry with
      `EntryIsDirectoryException` before any open, on this route and the path route alike.
      `BlockFile.Dispose` closes the handle and any it replaced, so index disposal, last detach and a retired lineage's
      finalizers release it with the mapping. Until then the open directory handle can keep the volume from being
      dismounted, ejected or formatted without force; an index whose entries were never opened by id holds none. The
      open takes no borrow: one already in the kernel finishes, and one that finds the handle closed by a release
      throws the same `ObjectDisposedException` as any read of a released entry. A returned handle or stream does not
      depend on the shared handle.
    - **Resident page release**: `FileIndex.ReleaseResidentPages()` is the consumer's explicit, advisory way to drop the
      block's mapped pages (the whole view) from the process working set; MFTLib never calls it itself and no query,
      watch or rescan trims. It takes no query borrow: `BlockFile.TryReleaseResidentPages` pairs `TryTakeAccess` with
      `ReturnAccess` directly, so `BlockFile.Dispose` drains the call before unmapping, and the call skips a block whose
      release has begun or that is disposed. It uses
      `VirtualUnlock` on Windows, whose FALSE with `ERROR_NOT_LOCKED` (158) is the success signal for a never-locked range,
      or `madvise(MADV_DONTNEED)` elsewhere. Never `DiscardVirtualMemory` or `OfferVirtualMemory` (they corrupt writable
      file views) and never `MADV_PAGEOUT` (it evicts the page cache). The mapping stays valid and trimmed pages fault
      back from the page cache, so the call changes no result and is safe beside concurrent readers and writers: dirty
      pages are written back by the operating system, not discarded. It returns false when there is no available block, the
      block is released or the operating system refuses. Pages come back by soft fault, so the next query pays for them.
      The per-block test seam is `BlockFile.Hooks._trimViewRange`.

    - **One row per file**: a file with several hard links has one row per link, and every query returns each of them.
      `SearchQuery.OneRowPerFile` keeps the first matching row of each file: a query passes rows in ascending order, record
      rows before link rows, and keeps a bit per file record number (`FileClaims`). A record row that matches claims its
      file; a link row is returned only when its file is unclaimed. The query reads the row index and the link entry's
      record number and walks no chain, which is safe only under the write gate, so no writer state is needed beyond the
      link entry itself. A file whose first name was removed, or does not match, is returned by one of its matching links.
      A link removed or added while a query runs never makes a file that keeps an unchanged matching row appear twice or
      not at all. Parallel scans collect every match and drop later rows of a file once the partitions are concatenated.
      A scan that captured no link row, which includes every walk root, does none of this; a walk root has a key per path.
      It is refused with `IncludeDeleted`, where a removed name of a live file would stand for the file.

    - **Handle incarnation**: a `FileEntry` captures the sequence number its row held when it was minted
      (`ushort`; a walk block, which the journal never mutates, captures zero). A handle on a link row captures the slot's
      reuse counter instead. Its row index is only a slot, so `Open`, inline content reads and a query handle's
      `RecordKey` take the file's record and sequence numbers from the link entry at access time, and only while the
      counter still matches: a query handle whose link slot was reused throws from `RecordKey` rather than naming the new
      link's file, while a `FileChange` handle on a link row captures the file's record and sequence numbers at the
      mutation so its `RecordKey` stays readable after slot reuse. `BlockWriter.TryWriteRow` stores the supplied NTFS sequence number exactly, publishing it
      before it overwrites the columns. A `FileEntry` is bound to the NTFS file reference (record number plus
      sequence number) it was created from. Distinct file references never alias; a reference NTFS itself reuses
      (a freed record's incremented sequence number handed to the next file, which a scan with freed records
      imports as a tombstone that the next create then matches) is the same reference, and the library does not
      pretend otherwise. The journal ignores a delete or other mutation whose record names a different sequence
      number than the live row holds, because it belongs to an earlier incarnation a scan already superseded; a
      stored sequence of zero means the producer recorded none. A create that rewrites a live row with the same
      number is a refresh of one incarnation. Row-backed access validates incarnation: each such
      read checks the handle against the row, and the writer publishes the new sequence before it overwrites the
      columns. A reader that pauses between its identity check and a column read can observe the replacement's
      columns, and no lock is taken on the read path. A caller that needs identity and columns together
      re-checks `IsDeleted` after reading, or reads the `FileChange` event fields. When a journal create reuses a deleted record's slot, every handle minted for the earlier file is
      superseded: `IsDeleted` is true, `Open` and `OpenStream` throw `FileNotFoundException` before any open-by-id call, `Children`
      returns an empty list, `Subtree` rejects it with `ArgumentException`, and every row column (`Name`, `Path`,
      `Parent`, `Size`, `IsSizeKnown`, `LastObservedSize`, `LastWriteTime`, `IsLastWriteTimeKnown`, `Attributes`, `IsDirectory`) throws
      `InvalidOperationException`, all through one shared check. `Root` and `RecordKey` stay readable for a superseded handle while its block remains unreleased, except `RecordKey` of a query handle on a reused link slot. `RecordKey.SequenceNumber` is the handle's captured sequence, not the row's current value, so the retained and replacement handles have different keys. Walk keys carry sequence zero and hold only within one scan. Equality
      compares the view's root block, row index and sequence number. A rename or move of the
      same file keeps its sequence number, so its handles keep tracking it. A `Deleted` `FileChange` whose slot was
      reused reports `Entry.IsDeleted`, `Entry.Root` and `Entry.RecordKey`; `Name`, `Path`, `PreviousPath` and `Timestamp` carry the event facts.

    - **Implicit subtree of a directory view**: a directory root on an NTFS volume reads the whole-volume block, so
      every row scan restricts rows to the view's subtree with a `SubtreeMembership` (an explicit `Subtree` anchor
      uses the same test). One membership per root scan is shared by its parallel partitions: two bit sets say
      whether a row's verdict is known and whether it is inside, a writer publishes `inside` with `Interlocked.Or`
      before `known`, and a reader reads `known` with `Volatile.Read` before `inside`, so each directory's ancestry is
      climbed once per query. Verdicts are deterministic, so racing writers agree. Admission rechecks the view's row
      and answers empty when the directory is out of the block.
    - **Subtree anchors**: `SearchQuery.Subtree` names a handle's row in its root block. `Search`, `Enumerate` and `EnumerateRows`
      reject `Subtree = default(FileEntry)` with `ArgumentException` on call entry, before any borrow. Each then
      resolves the anchor once, through one shared helper, against the snapshot the query borrowed, so a
      publication that lands after admission cannot turn validation into a check-then-use race. A released anchor
      throws `ObjectDisposedException`. An anchor whose own `RootBlock` is not one of the borrowed blocks
      (another index, another view of the same volume, or a block a rescan replaced),
      or that a newer file has superseded by reusing its row slot, throws `ArgumentException`. For `Enumerate` and
      `EnumerateRows` the borrow is taken at the first `MoveNext` and at `GetEnumerator`, so those rejections
      surface there, and the borrow is returned when they do. Rescanning a different root publishes a new
      snapshot without invalidating the anchor. A
      retained handle stays readable against its original block, and a caller reacquires an anchor from the
      current index before each query that follows a rescan of the anchor's root.

    - **Paths**: `FileEntry.Path` is the root block's root directory joined with the entry's
      name chain using the host separator. For a live entry of a real source it is an openable
      filesystem path, and `FileIndex.Find` accepts it back when the index's root directory is a prefix of the path
      (on a `FileIndexSet`, the lookup goes to the outermost available member whose root contains the path, with no fallback on a miss). A dump entry renders a virtual `dump:/X` path that
      `Open` and `OpenStream` refuse. A detached row renders its bare name; its descendants extend that name with
      the root kind's separator and no root prefix. A row whose parent link is broken is detached in
      this sense, whatever its stored column says: the link is broken when it is out of range or names a
      row that is not an in-use directory, either a slot no producer wrote or a live file
      ([Row](index-format.md#row)). `Parent`, `Children`, subtree membership and `Find` apply the same rule, so
      such a row has no parent, a file has no children, and `Find` descends through directories only. `Find` skips deleted
       entries, so a deleted entry's path does not resolve.
       Path construction keeps at most 128 captured name identifiers and visited rows in per-call
       stack scratch, sizes the result from immutable pool names, then copies ASCII or UTF-16
       directly into the returned string. A delete-pending directory keeps its captured path for its own
       entry and event; a descendant uses only the terminal segment of that stored path, even after name
       compaction removes the original bare name. No borrowed name span escapes the call and no
       intermediate ancestor strings or retained path cache are created.

    - **Writer lifetime**: every internal `BlockWriter` operation holds a `BlockAccessScope` on its
      `BlockFile` for the operation's whole duration. `BlockFile.Dispose` refuses new scopes when
      it begins and waits for outstanding ones before unmapping, so a write racing disposal either
      completes against mapped memory or, if it arrives after disposal began, fails with
      `ObjectDisposedException` instead of dereferencing an unmapped view. Raw `BlockFile`
      property reads are not serialized against disposal; readers go through snapshot borrows.
      `JournalMutator.ApplyUntilRefusal` additionally holds one access scope for each applied range, including
      incarnation checks, handle creation and event path materialization between writer calls.
      Disposal waits for that scope too; nested writer calls after disposal begins can still
      throw `ObjectDisposedException`, returning the batch scope as application unwinds.

      The MFT row writer takes one access scope per parsed slice and validates that live scope against the
      target block before each row write. Its rows use the same name and descriptor publication path as a
      single-row write. Disposal drains the admitted slice before unmapping; returned scopes and scopes for
      another block cannot authorize a write. The scope ends before the next slice is requested. Cancellation, capacity exhaustion and exceptions unwind the scope normally.
