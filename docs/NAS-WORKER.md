# NAS change worker — architecture and stage 1 implementation

## Goal
Avoid repeatedly walking ~200,000 media files over SMB. Windows keeps its SQLite gallery and thumbnail cache; the NAS worker watches only user-selected local directories and publishes **metadata/change hints**, never media contents or ratings. The worker does not write or delete photos/videos. Existing SMB access remains the actual media transport.

## Deployment
- One Linux container/service per TrueNAS SCALE or unRAID host. Mount selected datasets/shares read-only; separate writable app-data volume for the worker SQLite journal.
- TrueNAS SCALE: worker sees local dataset paths, not its own SMB mount. unRAID: validate whether changes made through user shares, direct disk paths and mover are all observed; avoid counting physical and merged paths twice. Local reconciliation catches events that bypass a watched path.
- User config explicitly maps a server root ID + relative path to an already registered Windows UNC root. No automatic discovery of shares or whole disks.
- LAN-only authenticated API, TLS or a trusted encrypted private network with per-worker token, no internet exposure. Store secrets outside the repository. Windows pulls from worker so Windows inbound firewall changes are unnecessary.

## Protocol
- Each worker has a persistent random stream ID. Per-root journal events have monotonic sequence, operation (upsert/delete/rename/reconcile-required), relative path, metadata (size, modified time, optional creation time), and optional old relative path. No absolute host paths in wire events.
- Use Linux inotify with recursive directory watches (including newly-created/moved-in directories), debounce, and local metadata enumeration. Ignore TS fragments consistently. Do not follow symlinks or escape configured roots. A close-write or final rename is preferable to endless per-write events.
- API exposes initial paged metadata manifest with an atomic journal position, then bounded incremental pages after the last acknowledged sequence. Windows atomically applies each page and records its cursor in SQLite; retry is idempotent. If the Windows client is offline, the NAS retains journal entries. A stream ID change or expired cursor requests a fresh manifest.
- Windows validates normalized relative paths (no parent traversal, absolute paths, reparse-point escapes) and uses explicit root mappings. Metadata changes can trigger targeted SMB confirmation/ratings/thumbnail refresh; Linux creation times may be unavailable or differ from SMB, so retain existing known creation data unless independently verified.
- Delete/rename-old events must not directly wipe records on uncertain or offline sources. Confirm individual disappearance or reconcile a validated complete manifest generation. Preserve ratings/favorite state and source files.
- If inotify overflows, watch setup fails, directories move, worker restarts, storage is offline or the journal is incomplete, mark a gap and reconcile locally before emitting a complete manifest. Never infer mass deletion from an incomplete snapshot. Periodic local reconciliation is still needed; remove repetitive Windows full SMB scans only after worker integration is verified. Windows-only auto-index remains fallback.

## Implementation stages
1. Worker container and SQLite journal; test create/modify/delete/rename, directory changes, overflow/restart, read-only media, replay and local snapshot completeness.
2. Windows root mapping, authenticated pull client, durable per-root cursor transaction, safe reconciliation and status.
3. Deploy against test directories on TrueNAS/unRAID first; benchmark 200k files, restart both sides, disconnect/restore network, mover and direct disk access. Then opt in individual production shares.

Current Windows scan: committed changed batches persist; traversal stack and unseen snapshot are in memory, so a restarted full scan checks paths again. A future durable per-directory checkpoint could accelerate interrupted fallback scans, but must track reconciliation generations and filesystem changes while offline. The NAS journal/manifest approach avoids most full SMB traversals altogether.


## Stage 1 status (2026-12-30)
The standalone Linux worker is implemented under [nas-worker](../nas-worker/README.md).
The Windows client and deployment on actual TrueNAS remain **not implemented/tested**, respectively.
Media lives only on TrueNAS; unRAID is an optional independent backup destination.
Local SQLite WAL is the primary store, independent of MariaDB/PostgreSQL.
The v1 protocol uses global sequence, upsert/delete/reconcile_required/reconciled, size and
mtime_ns; rename is represented by delete/upsert, not an explicit rename event.
Manifest pages use a stable head or return 409 and require a restart. Local startup and
periodic reconciliation scan metadata; deletions are reconciled locally rather than
over SMB. Journal retention is unbounded in stage 1.
Online SQLite backup archives include the database and root configuration with checksums.
Restore into empty state rotates the stream and requires reconciliation; credentials,
media and Windows SQLite backups are separate.

## Stage 2 implemented (2026-12-31)
In the Windows library select a registered exact UNC root, click NAS Worker, enter
the endpoint (trusted HTTPS or HTTP on loopback only), worker root ID and API
token (not admin token). The token is stored in the user's Windows Credential
Locker; mapping settings are local JSON. The client confirms the shared
.fmg-root-id marker against the worker's authenticated root identity before
applying changes. Update worker first because older status lacks identity.
Initial manifest pages are collected completely at a stable head and validated
against count before committing. Delta pages use a durable per-source cursor
in the Windows SQLite transaction; deletion events require targeted SMB
confirmation. Root/stream gaps restart the manifest. Existing favorites,
creation timestamps and unchanged cached metadata are retained. New rows use
modified time as approximate creation time until verified elsewhere. The
first manifest uses RAM proportional to source size, not media contents.
A mapped source is excluded from automatic SMB scans even when the worker is
unreachable; manually choose Disable NAS in the source dialog to resume SMB
scans. Manual Check new files requests a complete NAS manifest for mapped roots.
The UI and C# smoke tests require actual Windows compilation and validation.
