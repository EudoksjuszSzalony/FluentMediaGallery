#!/usr/bin/env bash
# Run as root on TrueNAS SCALE. Explicitly selected host paths only.
set -euo pipefail
if [[ $EUID -ne 0 || $# -lt 2 ]]; then
  echo "Usage (root): $0 /mnt/apps/fmg important=/mnt/pool/path downloads=/mnt/pool/path" >&2
  exit 2
fi
BASE=$1; shift
HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
command -v docker >/dev/null
command -v python3 >/dev/null
docker compose version
# TrueNAS owns the Docker service lifecycle; never start it outside middleware.
if ! docker info --format '{{.ServerVersion}}' >/dev/null 2>&1; then
  echo "ERROR: Docker daemon is unavailable. Enable/start Apps in the TrueNAS UI, then rerun the installer." >&2
  exit 1
fi
# Never start a second worker on the same live state when Apps manages it.
if [[ -n "$(docker ps -a --filter label=com.docker.compose.project=ix-fmg-worker --format '{{.ID}}')" ]]; then
  echo "ERROR: TrueNAS Apps manages fmg-worker. Use prepare-truenas-app.sh then edit the existing Apps YAML." >&2
  exit 1
fi
UID_FMG="$(id -u fmg-worker)"
GID_FMG="$(id -g fmg-worker)"
[[ "$UID_FMG" != 0 && "$GID_FMG" != 0 ]]
[[ -d "$BASE" && ! -L "$BASE" ]]
BASE="$(realpath -e -- "$BASE")"
[[ "$BASE" == /mnt/* ]]
# All directories below are dedicated app data, never media.
runuser -u fmg-worker -- mkdir -p -- "$BASE/config" "$BASE/state" "$BASE/backups"
mkdir -p -- "$BASE/secrets"
export FMG_BASE="$BASE" FMG_CODE="$HERE" UID_FMG GID_FMG
python3 - "$@" <<'PY'
import ipaddress, json, os, re, secrets, ssl, sys, tempfile
from pathlib import Path
base=Path(os.environ["FMG_BASE"])
uid,gid=int(os.environ["UID_FMG"]),int(os.environ["GID_FMG"])
def atomic(path, content, owner=None, exclusive=False):
    if path.is_symlink(): raise RuntimeError(f"Unexpected symlink: {path}")
    if exclusive and path.exists(): return
    fd,tmp=tempfile.mkstemp(dir=path.parent,prefix=".fmg-")
    try:
        with os.fdopen(fd,"w") as f:
            if owner: os.fchown(f.fileno(),*owner)
            f.write(content); f.flush(); os.fsync(f.fileno())
        if exclusive:
            # Never replace an existing secret or marker.
            os.link(tmp,path)
        else:
            os.replace(tmp,path)
    finally:
        if os.path.exists(tmp): os.unlink(tmp)
def dump(obj): return json.dumps(obj,indent=2)+"\n"
for name in ("config","state","backups","secrets"):
    p=base/name
    if p.is_symlink() or not p.is_dir(): raise RuntimeError(f"Invalid app directory: {p}")
mounts=[]; roots=[]; volumes=[]
seen=set()
prior=base/"secrets/mounts.json"
old_mounts=json.loads(prior.read_text())["mounts"] if prior.exists() else []
for arg in sys.argv[1:]:
    rid, sep, raw=arg.partition("=")
    if not sep or not re.fullmatch(r"[A-Za-z0-9_-]{1,48}",rid) or rid in seen:
        raise ValueError("Invalid/duplicate source ID")
    seen.add(rid)
    src=Path(raw)
    if not src.is_absolute() or src.resolve(strict=True)!=src or not src.is_dir() or not str(src).startswith("/mnt/"):
        raise ValueError(f"Source must be a real canonical /mnt directory: {src}")
    if src==base or base in src.parents or src in base.parents:
        raise ValueError("Media and app directories must not overlap")
    if any(src==Path(m["host"]) or src in Path(m["host"]).parents or Path(m["host"]) in src.parents for m in mounts):
        raise ValueError("Host mounts must not overlap")
    dst="/media/"+rid
    # Keep path-to-mount mapping stable across reinstall.
    for old in old_mounts:
        if old["path"]==dst and old["host"]!=str(src):
            raise ValueError("Do not reuse a mount ID for a different host path")
    mounts.append({"path":dst,"host":str(src),"label":rid})
    volumes.append({"type":"bind","source":str(src),"target":dst,"read_only":True,"bind":{"create_host_path":False}})
if any(old not in mounts for old in old_mounts):
    raise ValueError("Reinstall must retain existing mounts; disable a source in WebGUI instead")
for m in mounts:
    src=Path(m["host"])
    marker=src/".fmg-root-id"
    if marker.is_symlink() or (marker.exists() and not marker.is_file()):
        raise ValueError("Invalid marker")
    if not marker.exists():
        # This is the only intentional modification inside selected media roots.
        # Existing media and ACLs are unchanged.
        with marker.open("x",encoding="utf-8") as f: f.write(secrets.token_hex(24)+"\n")
    identity=marker.read_text().strip()
    if not identity: raise ValueError("Empty marker")
    roots.append({"id":m["label"],"path":m["path"],"marker":identity,"enabled":True})
if len({r["marker"] for r in roots})!=len(roots): raise ValueError("Duplicate root markers")
config=base/"config/worker.json"
if not config.exists():
    atomic(config,dump({"roots":roots,"reconcile_seconds":1800,"backup_seconds":86400}),(uid,gid),exclusive=True)
for name in ("api-token","admin-token"):
    atomic(base/"secrets"/name,secrets.token_hex(32)+"\n",(uid,gid),exclusive=True)
atomic(prior,dump({"mounts":mounts}),(uid,gid))
# Optional direct HTTPS. The default continues to be HTTP on loopback only.
tls_config=base/"secrets/https.json"
tls=json.loads(tls_config.read_text()) if tls_config.exists() else None
requested=[os.environ.get(x) for x in ("FMG_HTTPS_BIND","FMG_TLS_CERT","FMG_TLS_KEY")]
if any(requested):
    if not all(requested): raise ValueError("Set FMG_HTTPS_BIND, FMG_TLS_CERT and FMG_TLS_KEY together")
    bind, cert, key=requested
    ip=ipaddress.ip_address(bind)
    if ip.version!=4 or ip.is_unspecified or ip.is_multicast or not ip.is_private:
        raise ValueError("Use an explicit private IPv4 address, not a wildcard")
    ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(cert,key)  # Reject mismatched/invalid key before replacing files.
    # Read only; never change ownership or permissions of original NAS certificate.
    atomic(base/"secrets/tls.crt",Path(cert).read_text(),(uid,gid))
    atomic(base/"secrets/tls.key",Path(key).read_text(),(uid,gid))
    tls={"bind":bind}
    atomic(tls_config,dump(tls),(uid,gid))
if tls:
    ip=ipaddress.ip_address(tls["bind"])
    if ip.version!=4 or ip.is_unspecified or ip.is_multicast or not ip.is_private:
        raise ValueError("Invalid persisted HTTPS bind")
ports=[f"{tls['bind']}:8766:8766"] if tls else ["127.0.0.1:8766:8766"]
tls_args=["--tls-cert","/secrets/tls.crt","--tls-key","/secrets/tls.key"] if tls else []
for name in ("config","state","backups","secrets"):
    volumes.append({"type":"bind","source":str(base/name),"target":"/"+name,"read_only":name=="secrets","bind":{"create_host_path":False}})
compose={"services":{"fmg-worker":{
    "build":{"context":os.environ["FMG_CODE"]},"restart":"unless-stopped",
    "user":f"{uid}:{gid}","read_only":True,"cap_drop":["ALL"],
    "security_opt":["no-new-privileges:true"],"tmpfs":["/tmp"],
    "ports":ports,"volumes":volumes,
    "command":["serve","--host","0.0.0.0","--token-file","/secrets/api-token","--admin-token-file","/secrets/admin-token","--mount-catalog","/secrets/mounts.json","--backup-dir","/backups"]+tls_args
}}}
atomic(base/"compose.generated.json",dump(compose))
PY
DC=(docker compose --project-name fmg-worker -f "$BASE/compose.generated.json")
"${DC[@]}" config --quiet
"${DC[@]}" build
# Test direct bind mounts under the real container identity. Never change host
# media ACLs or run as root inside the container to work around failures.
"${DC[@]}" run --rm --no-deps --entrypoint python fmg-worker -c '
import json, os
from pathlib import Path
for name in ("worker.py","web_admin.py","admin.html","admin.js"):
    p=Path("/app")/name
    if not os.access(p,os.R_OK):
        raise PermissionError(f"Image asset unreadable: {p}; uid={os.getuid()} gid={os.getgid()} mode={oct(p.stat().st_mode & 0o777)}")
    if os.access(p,os.W_OK):
        raise PermissionError(f"Image asset unexpectedly writable: {p}")
print(f"PASS: image assets readable as uid={os.getuid()} gid={os.getgid()}")
from worker import load_config, root_ok
from web_admin import Admin
cfg=load_config(Path("/config/worker.json"))
catalog=json.loads(Path("/secrets/mounts.json").read_text())
for mount in catalog["mounts"]:
    p=Path(mount["path"])
    with os.scandir(p) as entries: next(entries,None)
    assert os.access(p,os.R_OK|os.X_OK), f"Cannot read mount {p}"
    assert not os.access(p,os.W_OK), f"Media mount unexpectedly writable {p}"
for root in cfg["roots"]:
    if root.get("enabled",True):
        assert root_ok(root), "Marker inaccessible: "+root["path"]
for p in ("/config","/state","/backups"):
    assert os.access(p,os.W_OK|os.X_OK), f"App directory cannot be written: {p}"
for p in ("/secrets/api-token","/secrets/admin-token"):
    assert len(Path(p).read_text().strip())>=32
if Path("/secrets/https.json").exists():
    import ssl
    ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER).load_cert_chain("/secrets/tls.crt","/secrets/tls.key")
    print("PASS: TLS certificate/key readable and matching")
print("PASS: direct media mounts, root markers and app permissions")
'
"${DC[@]}" up -d --no-build
"${DC[@]}" ps
if [[ -f "$BASE/secrets/https.json" ]]; then
  echo "HTTPS enabled on configured LAN address:8766; use the hostname in the certificate SAN."
else
  echo "Admin: http://127.0.0.1:8766/ (SSH tunnel or trusted TLS reverse proxy only)"
fi
echo "Admin credential stored in $BASE/secrets/admin-token; API credential separate."
echo "Logs: docker compose --project-name fmg-worker -f '$BASE/compose.generated.json' logs --tail=100"
