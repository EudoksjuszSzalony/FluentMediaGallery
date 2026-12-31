#!/usr/bin/env bash
# Prepare, but do not migrate or stop the running worker.
set -euo pipefail
if [[ $EUID -ne 0 || $# -ne 1 ]]; then
  echo "Usage (root): $0 /mnt/apps/fmg" >&2
  exit 2
fi
BASE="$(realpath -e -- "$1")"
HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
[[ "$BASE" == /mnt/* && -f "$BASE/compose.generated.json" ]]
docker info --format '{{.ServerVersion}}' >/dev/null
REV="$(git -C "$HERE" rev-parse --short=12 HEAD)"
IMAGE="fmg-worker-local:$REV"
docker build -t "$IMAGE" "$HERE"
# Preserve exact current host binds, TLS settings, UID/GID and command.
# Only the image/build mechanism changes. No credentials in Compose JSON.
export BASE IMAGE
python3 - <<'PY'
import json, os, tempfile
from pathlib import Path
base=Path(os.environ["BASE"])
config=json.loads((base/"compose.generated.json").read_text())
service=config["services"]["fmg-worker"]
service.pop("build",None)
service["image"]=os.environ["IMAGE"]
service["pull_policy"]="never"
# TrueNAS creates and manages its own Compose project.
out=base/"truenas-app.generated.yaml"
fd,tmp=tempfile.mkstemp(dir=base,prefix=".fmg-app-")
try:
    with os.fdopen(fd,"w") as f:
        # JSON is a valid YAML document, so no additional dependency needed.
        json.dump({"services":{"fmg-worker":service}},f,indent=2)
        f.write("\n"); f.flush(); os.fsync(f.fileno())
    os.replace(tmp,out)
finally:
    if os.path.exists(tmp): os.unlink(tmp)
PY
docker compose -f "$BASE/truenas-app.generated.yaml" config --quiet
docker image inspect "$IMAGE" --format '{{.Id}}' >/dev/null
echo "Prepared $BASE/truenas-app.generated.yaml (image $IMAGE)."
echo "The existing worker is still running. See TRUENAS-INSTALL.md for the safe cutover."
