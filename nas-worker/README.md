# FluentMediaGallery NAS worker — stage 1 (Linux / TrueNAS SCALE)

Standalone metadata change journal, not yet connected to the Windows application.
It reads only configured roots; it does not read media contents, ratings or thumbnails,
and never writes to media. It does not expose media downloads. It excludes .ts
download fragments. SQLite WAL state stays on TrueNAS; no MariaDB/PostgreSQL dependency.

## Managed TrueNAS installation and WebGUI

For automated installation, explicit read-only mounts, local JSON configuration and the authenticated browser administration panel, see [TRUENAS-INSTALL.md](TRUENAS-INSTALL.md). The manual Compose examples below still work without WebGUI.

## Deployment prerequisites

Use a dedicated local dataset for state, config and backups, outside the monitored
media tree. Keep the state on a local filesystem, not SMB/NFS. Set the actual
dataset paths and UID/GID of an account with adequate ACLs (read/traverse media,
read config, read/write state and backups). Do not run as root. The example uses
one mounted media root; for multiple datasets add read-only bind mounts and entries
in worker.json. Do not monitor overlapping roots.

1. Copy worker.example.json to the host config directory as worker.json.
   Give each root a distinct ID and random marker string; its path is the container
   path. As NAS administrator, explicitly create a plain-text file named
   .fmg-root-id at the root of each real media dataset containing the corresponding
   marker. The worker refuses to reconcile a missing/mismatched marker. Never
   put a marker on the empty underlying mount point.
2. Create a file named token in the config directory with a random secret
   of at least 32 ASCII characters (e.g. openssl rand -hex 32); grant access
   only to the worker account. Do not commit the file or send the token in chat.
3. Create a local .env beside compose.yaml, replacing all placeholders with
   real existing directories and user IDs:

   ```dotenv
   FMG_MEDIA_PATH=/mnt/POOL/MEDIA
   FMG_CONFIG_PATH=/mnt/POOL/fmg/config
   FMG_STATE_PATH=/mnt/POOL/fmg/state
   FMG_BACKUP_PATH=/mnt/POOL/fmg/backups
   FMG_UID=1000
   FMG_GID=1000
   FMG_BIND_IP=127.0.0.1
   ```

4. Deploy the Compose project on TrueNAS SCALE using its supported Docker/Compose
   deployment mechanism. For a shell with Docker Compose available, from this
   directory: `docker compose up -d --build`. View logs with
   `docker compose logs -f fmg-worker`. The real TrueNAS deployment has not yet
   been verified; start against a test dataset first.
5. The HTTP API is loopback-only by default. For Windows integration, arrange a
   TLS reverse proxy or other trusted encrypted connection and restrict access
   to the client LAN/VPN. The bearer token is not encryption. Do not expose port
   8766 directly to the Internet.


### Two separate media roots (optional)

Use `compose.two-roots.yaml` alongside the original Compose file and copy
`worker.two-roots.example.json` as the starting configuration. Set
`FMG_MEDIA_PATH` and `FMG_MEDIA_PATH_2` to the two real host directories;
the container sees them as /media and /media-2 respectively. Replace both
marker placeholders with independently generated values. The IDs important
and downloads are example stable client mapping keys. Keep actual host paths,
UNC mappings, UID/GID and secrets in local configuration, outside Git.
For this deployment use both Compose files for every lifecycle command:

```sh
docker compose -f compose.yaml -f compose.two-roots.yaml config --quiet
docker compose -f compose.yaml -f compose.two-roots.yaml up -d --build
docker compose -f compose.yaml -f compose.two-roots.yaml logs -f fmg-worker
```

On TrueNAS create a dedicated local service user and primary group via
Credentials > Users. Do not grant SMB, SSH, shell, TrueNAS administration
or sudo access. Use its actual numeric UID/GID in Compose. Ensure an
account can traverse parent directories and read/list only the selected
media subtrees; use filesystem ACLs (not SMB share permissions).
Do not reset or recursively replace existing ACLs/ownership on a shared
parent dataset. Check the actual ACL type and permissions before applying
a narrow grant. Keep configuration read-only inside the container; state
and backups must be writable. The media mounts are separately read-only.
Check that actual roots are mounted, not empty mountpoint directories,
before creating root markers.

## Synchronization and recovery

On start and periodically (default 30 minutes), the worker scans locally using
staging and atomic commits. Changes to ordinary files are observed through
recursive inotify watches (completed writes, moves, attributes); deletions and
directory changes schedule a local reconciliation. A failed scan keeps the previous
index and marks the root incomplete. A missing root marker or inotify overflow
requires reconciliation. If inotify watch resources are exhausted, the root
stays incomplete; check host limits and logs before changing host settings.
There is no persistent inotify queue while the worker is off; startup reconciles
the actual filesystem. Reconciliation restarts after interruption; committed
database/journal state survives.

Authenticated GET endpoints (Authorization: Bearer TOKEN):
- /v1/status: protocol, stream, head and per-root count/completion/last scan/error.
- /v1/events?stream=ID&after=SEQ&limit=500: ordered journal with next cursor.
- /v1/manifest?stream=ID&root=ROOT&at=HEAD&after=PATH&limit=500:
  paginated metadata inventory; use the same head throughout, restart on 409,
  stop when next is null. A root must be complete. Concurrent changes invalidate
  a paginated inventory instead of silently publishing an inconsistent list.

Future Windows client must map root IDs to UNC shares, commit events and cursor
atomically, reconcile manifests on stream change/gap, and never delete local
records from a partial inventory. The journal currently retains all events;
bounded retention and client acknowledgments are future work.

## Backups

Automatic consistent ZIP backup every 24 hours (configurable); first backup
after startup if none is recent. Includes SQLite snapshot, root configuration
and checksums, **not** media, Windows favorites, API token or user ACLs.
No automatic deletion of archives. Save the secret separately.
Manual online backup:

```sh
docker compose exec fmg-worker python /app/worker.py backup --out /backups
```

Copy completed ZIP files asynchronously to a separate unRAID backup dataset
or another independent storage target. Keep the live backup location local,
so an unRAID outage does not block the worker. Use NAS snapshots/replication
for the configuration/secret as well, with restricted access.

Restore only from trusted archives. Restore into a new empty local directory
owned by the worker account, not over the old database. With the new directory
mounted at /restore, for example:

```sh
docker compose run --rm --no-deps -v "$NEW_STATE:/restore" fmg-worker --state /restore restore --archive /backups/fmg-worker-EXAMPLE.zip
```

Set NEW_STATE and archive filename to the real values first. Restore verifies
checksums and SQLite integrity, writes recovered-worker.json, and changes the
stream identifier so old cursor values cannot be misinterpreted. Compare recovered
configuration with the active configuration and preserve the original token (or
rotate and update clients). Stop the old service, point FMG_STATE_PATH in .env to
NEW_STATE, then recreate the service. Keep the old state as rollback. Startup
reconciles all roots before offering complete manifests. A restored worker cannot
by itself restore the separate Windows SQLite database; include that database
in the Windows backup plan.

## Test

On Linux with Python 3.12+ (stdlib only): `python3 -m unittest -v`.
Tests cover local scan/diff, .ts exclusion, root loss, Linux inotify, API auth,
backup/restore, cursor invalidation and refusal to overwrite existing state.
