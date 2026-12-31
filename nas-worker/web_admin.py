"""Small same-origin, authenticated admin API for an explicitly mounted media allowlist."""
import contextlib
import hmac
import json
import os
import secrets
import ssl
import time
from http.cookies import SimpleCookie, CookieError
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
    def __init__(self, config, token_file, catalog, journal, api_token=None):
        self.config = config
        self.token = token_file.read_text().strip()
        if len(self.token) < 32 or not self.token.isascii():
            raise ValueError("Invalid admin token")
        self.mounts = json.loads(catalog.read_text())["mounts"]
        self.journal = journal
        self.api_token = api_token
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

    # Only the signed, expiring session is persisted by the browser. The raw
    # administrator token is not stored in localStorage or in the cookie.
    SESSION_COOKIE = "fmg_admin_session"
    SESSION_SECONDS = 30 * 24 * 60 * 60

    def sign_session(self, payload):
        return hmac.digest(self.token.encode(), ("fmg-admin-session:" + payload).encode(), "sha256").hex()

    def new_session(self, remember):
        ttl = self.SESSION_SECONDS if remember else 12 * 60 * 60
        payload = str(int(time.time()) + ttl) + "." + secrets.token_hex(24)
        return payload + "." + self.sign_session(payload)

    def valid_session(self, handler):
        try:
            cookies = SimpleCookie(handler.headers.get("Cookie", ""))
            value = cookies[self.SESSION_COOKIE].value
            expiry, nonce, signature = value.split(".")
            now = int(time.time())
            if not now < int(expiry) <= now + self.SESSION_SECONDS or len(nonce) != 48:
                return False
            return hmac.compare_digest(signature, self.sign_session(expiry + "." + nonce))
        except (CookieError, KeyError, ValueError, TypeError):
            return False

    def bearer_auth(self, handler):
        return hmac.compare_digest(handler.headers.get("Authorization", "").encode(), ("Bearer " + self.token).encode())

    def auth(self, handler):
        return self.bearer_auth(handler) or self.valid_session(handler)

    def same_origin(self, handler):
        try:
            origin = urlsplit(handler.headers.get("Origin", ""))
            host = handler.headers.get("Host", "")
            # HTTPS reverse proxies may terminate TLS before the loopback worker.
            return origin.scheme in ("https", "http") and origin.netloc == host and not origin.path and not origin.query and not origin.fragment
        except ValueError:
            return False

    def cookie(self, handler, value, remember=False, clear=False):
        result = self.SESSION_COOKIE + "=" + value + "; Path=/admin; HttpOnly; SameSite=Strict"
        if isinstance(handler.connection, ssl.SSLSocket) or handler.headers.get("Origin", "").startswith("https://"):
            result += "; Secure"
        if clear:
            result += "; Max-Age=0"
        elif remember:
            result += "; Max-Age=" + str(self.SESSION_SECONDS)
        return result

    def session_reply(self, handler, value, remember=False, clear=False):
        data = b'{"ok":true}'
        handler.send_response(200)
        handler.send_header("Content-Type", "application/json")
        handler.send_header("Cache-Control", "no-store")
        handler.send_header("Set-Cookie", self.cookie(handler, value, remember, clear))
        handler.send_header("Content-Length", str(len(data)))
        handler.end_headers()
        handler.wfile.write(data)

    def read_body(self, h):
        n = int(h.headers.get("Content-Length", "0"))
        if not 0 < n <= 16384 or h.headers.get("Content-Type") != "application/json":
            raise ValueError("Invalid request")
        body = json.loads(h.rfile.read(n))
        if not isinstance(body, dict):
            raise ValueError("Invalid request")
        return body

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
        if path in ("/admin/config", "/admin/keys"):
            if not self.auth(h):
                h.reply(401, {"error": "Unauthorized"})
            elif path == "/admin/keys":
                # Never include API credentials in status/config or ordinary logs.
                h.reply(200, {"api_token": self.api_token})
            else:
                with self.lock:
                    h.reply(200, self.snapshot())
            return True
        return False

    def handle_post(self, h):
        path = urlsplit(h.path).path
        if path not in ("/admin/config", "/admin/login", "/admin/logout"):
            return False
        # Cookie-authenticated writes and login require the browser's exact
        # same-origin header. Bearer-only API clients aren't subject to CSRF.
        if (path != "/admin/config" or not self.bearer_auth(h)) and not self.same_origin(h):
            h.reply(403, {"error": "Origin rejected"})
            return True
        if path == "/admin/logout":
            self.session_reply(h, "", clear=True)
            return True
        if not self.auth(h):
            h.reply(401, {"error": "Unauthorized"})
            return True
        try:
            body = self.read_body(h)
            if path == "/admin/login":
                remember = body.get("remember", False)
                if type(remember) is not bool or not self.bearer_auth(h):
                    h.reply(401, {"error": "Unauthorized"})
                    return True
                self.session_reply(h, self.new_session(remember), remember)
            else:
                h.reply(202, self.apply(body))
        except (ValueError, KeyError, TypeError, OSError, RuntimeError) as e:
            h.reply(400, {"error": str(e)})
        return True
