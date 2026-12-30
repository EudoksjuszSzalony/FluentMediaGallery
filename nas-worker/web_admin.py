"""Small same-origin, authenticated admin API for an explicitly mounted media allowlist."""
import contextlib
import hmac
import json
import os
import tempfile
import threading
from pathlib import Path
from urllib.parse import urlsplit
from worker import load_config, root_ok

def atomic_config(path, cfg):
    fd, tmp = tempfile.mkstemp(dir=path.parent, prefix=".worker-", suffix=".json")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            json.dump(cfg, f, indent=2)
            f.write("\n")
            f.flush()
            os.fsync(f.fileno())
        # Validate using the same loader as worker startup.
        load_config(Path(tmp))
        os.replace(tmp, path)
        dfd = os.open(path.parent, os.O_DIRECTORY)
        try:
            os.fsync(dfd)
        finally:
            os.close(dfd)
    finally:
        if os.path.exists(tmp):
            os.unlink(tmp)

class Admin:
    def __init__(self, config, token_file, catalog, journal):
        self.config = config
        self.token = token_file.read_text().strip()
        if len(self.token) < 32 or not self.token.isascii():
            raise ValueError("Invalid admin token")
        self.mounts = json.loads(catalog.read_text())["mounts"]
        self.journal = journal
        self.reload = threading.Event()
        self.lock = threading.Lock()
        for r in load_config(config)["roots"]:
            self.allowed_path(r["path"])

    def allowed_path(self, text):
        p = Path(text)
        if not p.is_absolute() or ".." in p.parts:
            raise ValueError("Invalid source path")
        for mount in self.mounts:
            base = Path(mount["path"])
            if p == base or base in p.parents:
                # Reject symlinks at each level, not just the leaf.
                for part in (p, *p.parents):
                    if part.is_symlink():
                        raise ValueError("Symlink paths are not supported")
                    if part == base:
                        break
                return p
        raise ValueError("Path must be inside an approved read-only mount")

    def snapshot(self):
        cfg = load_config(self.config)
        return {"config": cfg, "mounts": self.mounts,
                "status": self.journal.query("/v1/status", {})[1],
                "reloading": self.reload.is_set()}

    def apply(self, body):
        with self.lock:
            if self.reload.is_set():
                raise RuntimeError("Reload already pending")
            cfg = load_config(self.config)
            roots = {r["id"]: r for r in cfg["roots"]}
            action = body.get("action")
            if action == "toggle":
                rid, enabled = body["id"], body["enabled"]
                if rid not in roots or type(enabled) is not bool:
                    raise ValueError("Unknown source or invalid flag")
                if enabled:
                    self.allowed_path(roots[rid]["path"])
                    if not root_ok(roots[rid]):
                        raise ValueError("Root marker missing or inaccessible")
                roots[rid]["enabled"] = enabled
            elif action == "add":
                rid = body["id"]
                if not isinstance(rid, str) or rid in roots:
                    raise ValueError("Source ID already exists or is invalid")
                p = self.allowed_path(body["path"])
                marker_file = p / ".fmg-root-id"
                if marker_file.is_symlink():
                    raise ValueError("Root marker cannot be a symlink")
                marker = marker_file.read_text(encoding="utf-8").strip()
                root = {"id": rid, "path": str(p), "marker": marker, "enabled": True}
                if not root_ok(root):
                    raise ValueError("Root marker missing or inaccessible")
                roots[rid] = root
            elif action == "intervals":
                for key, lo, hi in (("reconcile_seconds", 60, 86400), ("backup_seconds", 3600, 604800)):
                    val = body[key]
                    if type(val) is not int or not lo <= val <= hi:
                        raise ValueError("Interval out of range")
                    cfg[key] = val
            else:
                raise ValueError("Unknown action")
            cfg["roots"] = list(roots.values())
            atomic_config(self.config, cfg)
            self.reload.set()
            return {"saved": True, "reloading": True}

    def auth(self, handler):
        return hmac.compare_digest(handler.headers.get("Authorization", "").encode(), ("Bearer " + self.token).encode())

    def handle_get(self, h):
        path = urlsplit(h.path).path
        if path in ("/", "/admin", "/admin.js"):
            file = Path(__file__).with_name("admin.js" if path == "/admin.js" else "admin.html")
            data = file.read_bytes()
            h.send_response(200)
            h.send_header("Content-Type", "application/javascript; charset=utf-8" if path == "/admin.js" else "text/html; charset=utf-8")
            h.send_header("Content-Security-Policy", "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'")
            h.send_header("X-Content-Type-Options", "nosniff")
            h.send_header("Cache-Control", "no-store")
            h.send_header("Content-Length", str(len(data)))
            h.end_headers()
            h.wfile.write(data)
            return True
        if path == "/admin/config":
            if not self.auth(h):
                h.reply(401, {"error": "Unauthorized"})
            else:
                with self.lock:
                    h.reply(200, self.snapshot())
            return True
        return False

    def handle_post(self, h):
        if urlsplit(h.path).path != "/admin/config":
            return False
        if not self.auth(h):
            h.reply(401, {"error": "Unauthorized"})
            return True
        # Bearer authorization is never a cookie, and no CORS is enabled.
        try:
            n = int(h.headers.get("Content-Length", "0"))
            if not 0 < n <= 16384 or h.headers.get("Content-Type") != "application/json":
                raise ValueError("Invalid request")
            body = json.loads(h.rfile.read(n))
            if not isinstance(body, dict):
                raise ValueError("Invalid request")
            h.reply(202, self.apply(body))
        except (ValueError, KeyError, TypeError, OSError, RuntimeError) as e:
            h.reply(400, {"error": str(e)})
        return True
