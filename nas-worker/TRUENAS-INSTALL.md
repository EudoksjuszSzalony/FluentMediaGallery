# TrueNAS SCALE managed deployment + WebGUI

Run from a checkout of the public repository, on the TrueNAS host as root.
Example (replace paths and labels with your explicitly selected real paths):

```bash
bash nas-worker/install-truenas.sh /mnt/apps/fmg \
  important=/mnt/POOL/SHARE/important \
  downloads=/mnt/POOL/SHARE/downloads
```

Prerequisites: existing dedicated app dataset, existing local non-root
`fmg-worker` user/group, read/list/traverse access on selected media roots and
modify access on the app dataset. Docker Compose, Python 3 and runuser must be
available. No automatic changes to ACLs, ownership of media, passwords, or NAS
network settings. The installer writes one small .fmg-root-id file to each
explicitly selected media directory if absent; existing markers are preserved.
It builds the image and runs a permission preflight as the real container UID/GID
before starting the service. Inaccessible descendants can still cause incomplete
scans; inspect worker status instead of granting broader permissions.

The installer generates compose.generated.json locally: host paths are not
environment variables and are not pushed to GitHub. All selected media are
separately mounted read-only, no Docker socket/host root/privileged mode.
Config, state and backups are writable; the secrets bind is read-only.
The existing config, tokens and database are not overwritten on reinstall.
Use all the previous mount IDs/paths plus a new one to extend the allowlist.

The loopback-only GUI is at http://127.0.0.1:8766/. Access using an SSH
local-forward through an **existing authorized SSH account** or a trusted
HTTPS reverse proxy; no direct unauthenticated LAN exposure or certificate
verification bypass. Do not enable SSH for the worker account.
On the client, for example:

```sh
ssh -N -L 8766:127.0.0.1:8766 admin@TRUENAS
```

Open http://127.0.0.1:8766/ while the tunnel is active. Retrieve the admin token
locally from the NAS (root): `cat /mnt/apps/fmg/secrets/admin-token`.
Do not paste tokens in chat or commit them. The separate API token is stored
at secrets/api-token. The API token cannot modify admin configuration.

The GUI can enable/disable sources, add a new stable root ID for a marked
subdirectory under an approved mount, change scan/backup intervals and view
status/counts. Edits are saved atomically to config/worker.json; the service
reloads after its current operation. A disabled root remains in SQLite and is
reported incomplete/disabled; no deletion events are synthesized. To replace
a root, disable it and add a new ID with a distinct marker, never reuse a
previous root ID for a different path. Parent and child may not be enabled
simultaneously. New absolute host paths require a deliberate installer rerun
with the prior mount arguments plus the new path. Docker does not provide
safe dynamic access to arbitrary host directories solely through an unprivileged
WebGUI. The GUI cannot mount the host filesystem or create markers.

View logs and manual backup using:

```sh
docker compose --project-name fmg-worker -f /mnt/apps/fmg/compose.generated.json logs --tail=100
docker compose --project-name fmg-worker -f /mnt/apps/fmg/compose.generated.json exec fmg-worker python /app/worker.py backup --out /backups
```

Backups are local, then should be copied to independent storage. Keep
secrets, the local generated Compose file and mount catalog backed up separately.
No Windows client integration yet. Test on a small selected root first.

## Direct HTTPS on a selected LAN address
The installer supports optional FMG_HTTPS_BIND (explicit private IPv4 address
belonging to the NAS), FMG_TLS_CERT and FMG_TLS_KEY (PEM certificate chain and
matching unencrypted private key from your trusted local CA). Export these
only in the root shell for the installer, never paste certificate private keys
or API tokens into chat. Pick a hostname in its SAN and ensure Windows trusts
the issuer. Example:

```bash
export FMG_HTTPS_BIND=192.168.1.10
export FMG_TLS_CERT=/path/to/server-fullchain.pem
export FMG_TLS_KEY=/path/to/server-key.pem
bash nas-worker/install-truenas.sh /mnt/apps/fmg important=/mnt/POOL/SHARE/important
```

Include all previously configured mount arguments. The installer validates the
certificate/key pair, persists copies in the local secrets directory and binds
only the selected LAN IP; later reruns preserve HTTPS settings. The worker
serves TLS 1.2+ directly on port 8766. Use https://certificate-hostname:8766/
in the browser and Windows client. No certificate bypass, no public exposure.
For rotation, rerun with the new pair. Keep the existing CA trust chain and
restrict network access to the intended LAN/VPN. The existing loopback HTTP
mode remains the default if no HTTPS was configured. Actual TrueNAS TLS
deployment remains to test.

## Move an existing standalone deployment into TrueNAS Apps
A Compose project started in the shell is not registered in TrueNAS Apps.
TrueNAS Containers is a different subsystem. To use the Apps UI, prepare an
app definition from the existing local deployment:

```bash
git -C /mnt/apps/fmg/deployment pull --ff-only origin develop
bash /mnt/apps/fmg/deployment/nas-worker/prepare-truenas-app.sh /mnt/apps/fmg
cat /mnt/apps/fmg/truenas-app.generated.yaml
```

This builds a versioned local image and generates a Compose-compatible JSON/YAML
definition with the existing mounts, command, port/TLS, UID/GID and permissions;
no container is stopped. It sets pull_policy: never because the image is local,
not published to a registry. Verify the generated configuration before cutover.
Do not start two worker processes on the same state directory.

1. With the standalone worker still running, make a manual consistent backup:
   `docker compose --project-name fmg-worker -f /mnt/apps/fmg/compose.generated.json exec fmg-worker python /app/worker.py backup --out /backups`.
2. Stop only the standalone container (do not remove volumes or image):
   `docker compose --project-name fmg-worker -f /mnt/apps/fmg/compose.generated.json stop`.
3. In TrueNAS Apps > Discover Apps > menu > Install via YAML, name the app
   exactly fmg-worker and paste the complete generated YAML/JSON. Save.
4. Verify status, authentication, existing media counts and stream, and Windows
   synchronization. The installer does not change host data or tokens.
5. If Apps rejects the local image or startup fails, stop/remove the new app
   definition without deleting any host-path data, then restart the original
   stopped standalone container using its original compose.generated.json.
   Retain the old container until the new instance is verified.

For subsequent updates under Apps, pull develop, rerun prepare-truenas-app.sh,
then edit the existing Apps YAML to use the newly built image tag rather than
running the standalone installer again. A new NAS certificate/bind configuration
requires intentional updating of the generated deployment. Local images require
rebuilding after Docker image-store loss; persist application state and backup
separately. Actual Apps deployment and middleware handling of local image
pull_policy have not yet been verified on TrueNAS.

WebGUI administrator login can be remembered for 30 days on a trusted device.
The browser stores a signed HttpOnly session cookie, not the raw administrator
token. Logout clears that browser's cookie; a copied valid session expires or
is invalidated by changing the administrator token. Use HTTPS for normal LAN
access. The API key is revealed only by the authenticated admin page, with a
show/hide and copy action. It cannot grant admin authentication.
