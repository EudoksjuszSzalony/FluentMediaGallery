#!/usr/bin/env python3
"""Read-only NAS media index + durable change journal. Linux/Python stdlib only."""
import argparse
import contextlib
import ctypes
import errno
import fcntl
import hashlib
import hmac
import json
import logging
import os
import re
import select
import shutil
import sqlite3
import ssl
import stat
import struct
import tempfile
import threading
import time
import uuid
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path, PurePosixPath
from urllib.parse import parse_qs, urlsplit

LOG = logging.getLogger("fmg-worker")
FORMATS = {".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif", ".avif", ".dng",
           ".mp4", ".m4v", ".mov", ".mkv", ".avi", ".wmv", ".webm", ".mpg", ".mpeg", ".mts", ".m2ts", ".3gp"}
SCHEMA = """
CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY,value TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS roots(id TEXT PRIMARY KEY,identity TEXT NOT NULL,complete INTEGER NOT NULL DEFAULT 0,
    last_scan INTEGER,error TEXT);
CREATE TABLE IF NOT EXISTS media(root TEXT NOT NULL,path TEXT NOT NULL,size INTEGER NOT NULL,mtime_ns INTEGER NOT NULL,
    PRIMARY KEY(root,path));
CREATE TABLE IF NOT EXISTS events(seq INTEGER PRIMARY KEY AUTOINCREMENT,root TEXT NOT NULL,op TEXT NOT NULL,
    path TEXT,size INTEGER,mtime_ns INTEGER,created INTEGER NOT NULL);
"""

def connect(path):
    c = sqlite3.connect(path, timeout=30)
    c.row_factory = sqlite3.Row
    c.execute("PRAGMA busy_timeout=30000")
    return c

@contextlib.contextmanager
def locked_state(state):
    state.mkdir(parents=True, exist_ok=True)
    with (state / ".lock").open("a") as f:
        try:
            fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise RuntimeError("State already in use; stop worker first")
        yield

def load_config(path):
    cfg = json.loads(path.read_text(encoding="utf-8"))
    roots = cfg["roots"]
    if not isinstance(roots, list):
        raise ValueError("Roots must be a list")
    ids = set()
    for r in roots:
        if not re.fullmatch(r"[A-Za-z0-9_-]{1,48}", r["id"]) or r["id"] in ids:
            raise ValueError("Invalid/duplicate root id")
        ids.add(r["id"])
        if not isinstance(r.get("enabled", True), bool):
            raise ValueError("Invalid enabled flag")
        # The marker is created explicitly by the administrator, not this worker.
        # It prevents an empty/unmounted underlying directory from looking valid.
        r["path"] = str(Path(r["path"]))
        if not Path(r["path"]).is_absolute() or not isinstance(r.get("marker"), str) or not r["marker"]:
            raise ValueError("Each root needs an absolute path and unique marker value")
    for i, r in enumerate(roots):
        a = Path(os.path.normpath(r["path"]))
        r["path"] = str(a)
        for other in roots[:i]:
            b = Path(other["path"])
            if a == b or (r.get("enabled", True) and other.get("enabled", True) and (a in b.parents or b in a.parents)):
                raise ValueError("Overlapping roots are not supported")
    if len({r["marker"] for r in roots}) != len(roots):
        raise ValueError("Root markers must be unique")
    return cfg

def root_ok(root):
    p = Path(root["path"])
    try:
        return (stat.S_ISDIR(p.lstat().st_mode) and
                stat.S_ISREG((p / ".fmg-root-id").lstat().st_mode) and
                (p / ".fmg-root-id").read_text(encoding="utf-8").strip() == root["marker"])
    except (OSError, UnicodeError):
        return False

def supported(path):
    return PurePosixPath(path).suffix.lower() in FORMATS

def portable_path(path):
    # Reject ambiguous Windows names instead of allowing an escaping UNC path.
    return bool(path) and not path.startswith("/") and all(
        part not in ("", ".", "..") and not any(ch in part for ch in '\\:\x00')
        for part in path.split("/"))

class Journal:
    def __init__(self, path, roots):
        self.path = path
        with contextlib.closing(connect(path)) as c, c:
            c.execute("PRAGMA journal_mode=WAL")
            c.executescript(SCHEMA)
            c.execute("INSERT OR IGNORE INTO meta VALUES('stream',?)", (str(uuid.uuid4()),))
            existing = {r["id"]: r["identity"] for r in c.execute("SELECT id,identity FROM roots")}
            for root in roots:
                identity = root["marker"]
                if root["id"] in existing and existing[root["id"]] != identity:
                    raise ValueError("Root ID is already bound to another marker; use a new state/root ID")
                c.execute("INSERT OR IGNORE INTO roots(id,identity) VALUES(?,?)", (root["id"], identity))
            if set(existing) - {r["id"] for r in roots}:
                raise ValueError("Removing roots from an existing state requires a new state; no implicit deletion")

    @staticmethod
    def event(c, rid, op, path=None, size=None, mtime_ns=None):
        c.execute("INSERT INTO events(root,op,path,size,mtime_ns,created) VALUES(?,?,?,?,?,?)",
                  (rid, op, path, size, mtime_ns, int(time.time())))

    def gap(self, root, reason):
        with contextlib.closing(connect(self.path)) as c, c:
            old = c.execute("SELECT complete,error FROM roots WHERE id=?", (root["id"],)).fetchone()
            if old["complete"] or old["error"] != reason:
                self.event(c, root["id"], "reconcile_required")
            c.execute("UPDATE roots SET complete=0,error=? WHERE id=?", (reason, root["id"]))

    def scan(self, root, watch=lambda *_: None):
        rid = root["id"]
        if not root_ok(root):
            self.gap(root, "root marker missing or unavailable")
            return False
        # The staging table lives only in this connection. Don't hold a write
        # transaction over the directory walk; old published state stays intact.
        with contextlib.closing(connect(self.path)) as c:
            c.execute("CREATE TEMP TABLE stage(path TEXT PRIMARY KEY,size INTEGER,mtime_ns INTEGER)")
            stack = [(Path(root["path"]), "")]
            batch = []
            try:
                while stack:
                    directory, prefix = stack.pop()
                    watch(rid, directory, prefix)
                    with os.scandir(directory) as entries:
                        for ent in entries:
                            rel = f"{prefix}/{ent.name}" if prefix else ent.name
                            if not portable_path(rel) or ent.is_symlink():
                                continue
                            if ent.is_dir(follow_symlinks=False):
                                stack.append((Path(ent.path), rel))
                            elif supported(rel) and ent.is_file(follow_symlinks=False):
                                info = ent.stat(follow_symlinks=False)
                                batch.append((rel, info.st_size, info.st_mtime_ns))
                                if len(batch) >= 1024:
                                    c.executemany("INSERT INTO stage VALUES(?,?,?)", batch)
                                    batch.clear()
                c.executemany("INSERT INTO stage VALUES(?,?,?)", batch)
                c.commit()
                if not root_ok(root):
                    raise OSError("root marker disappeared during scan")
            except (OSError, UnicodeError) as e:
                c.rollback()
                self.gap(root, f"scan incomplete: {type(e).__name__}")
                return False
            # Single atomic merge/journal publish. A missing root never causes deletes.
            with c:
                c.execute("BEGIN IMMEDIATE")
                now = int(time.time())
                c.execute("""INSERT INTO events(root,op,path,size,mtime_ns,created)
                    SELECT ?, 'upsert',s.path,s.size,s.mtime_ns,? FROM stage s
                    LEFT JOIN media m ON m.root=? AND m.path=s.path
                    WHERE m.path IS NULL OR m.size<>s.size OR m.mtime_ns<>s.mtime_ns""", (rid, now, rid))
                c.execute("""INSERT INTO events(root,op,path,created)
                    SELECT ?, 'delete',m.path,? FROM media m
                    WHERE m.root=? AND NOT EXISTS(SELECT 1 FROM stage s WHERE s.path=m.path)""", (rid, now, rid))
                c.execute("DELETE FROM media WHERE root=? AND NOT EXISTS(SELECT 1 FROM stage s WHERE s.path=media.path)", (rid,))
                c.execute("""INSERT INTO media(root,path,size,mtime_ns) SELECT ?,path,size,mtime_ns FROM stage WHERE 1
                    ON CONFLICT(root,path) DO UPDATE SET size=excluded.size,mtime_ns=excluded.mtime_ns
                    WHERE media.size<>excluded.size OR media.mtime_ns<>excluded.mtime_ns""", (rid,))
                old = c.execute("SELECT complete FROM roots WHERE id=?", (rid,)).fetchone()
                if not old["complete"]:
                    self.event(c, rid, "reconciled")
                c.execute("UPDATE roots SET complete=1,last_scan=?,error=NULL WHERE id=?", (now, rid))
            return True

    def upsert(self, root, relative):
        if not supported(relative) or not portable_path(relative):
            return True
        if not root_ok(root):
            self.gap(root, "root marker missing or unavailable")
            return False
        p = Path(root["path"]) / relative
        try:
            # Never follow symlink directories, including ones replaced since watch setup.
            parent = p.parent
            while parent != Path(root["path"]):
                if not stat.S_ISDIR(parent.lstat().st_mode):
                    return False
                parent = parent.parent
            info = p.lstat()
            if not stat.S_ISREG(info.st_mode):
                return False
        except OSError:
            return False
        with contextlib.closing(connect(self.path)) as c, c:
            old = c.execute("SELECT size,mtime_ns FROM media WHERE root=? AND path=?", (root["id"], relative)).fetchone()
            if old is not None and (old["size"], old["mtime_ns"]) == (info.st_size, info.st_mtime_ns):
                return True
            c.execute("INSERT INTO media VALUES(?,?,?,?) ON CONFLICT(root,path) DO UPDATE SET size=excluded.size,mtime_ns=excluded.mtime_ns",
                      (root["id"], relative, info.st_size, info.st_mtime_ns))
            self.event(c, root["id"], "upsert", relative, info.st_size, info.st_mtime_ns)
        return True

    def query(self, route, params):
        def arg(name, default=""):
            return params.get(name, [str(default)])[0]
        with contextlib.closing(connect(self.path)) as c, c:
            c.execute("BEGIN")
            stream = c.execute("SELECT value FROM meta WHERE key='stream'").fetchone()[0]
            head = c.execute("SELECT COALESCE(MAX(seq),0) FROM events").fetchone()[0]
            envelope = {"protocol": 1, "stream": stream, "head": head}
            if route == "/v1/status":
                rows = c.execute("""SELECT r.id,r.identity,r.complete,r.last_scan,r.error,
                    (SELECT COUNT(*) FROM media m WHERE m.root=r.id) AS count FROM roots r ORDER BY r.id""")
                return 200, envelope | {"roots": [dict(row) for row in rows]}
            if arg("stream") != stream:
                return 409, envelope | {"error": "stream_changed"}
            limit = min(2000, max(1, int(arg("limit", 500))))
            if route == "/v1/events":
                after = int(arg("after", 0))
                if after < 0 or after > head:
                    return 409, envelope | {"error": "cursor_invalid"}
                rows = [dict(row) for row in c.execute("SELECT * FROM events WHERE seq>? ORDER BY seq LIMIT ?", (after, limit))]
                return 200, envelope | {"events": rows, "next": rows[-1]["seq"] if rows else after}
            if route == "/v1/manifest":
                rid = arg("root")
                root = c.execute("SELECT complete FROM roots WHERE id=?", (rid,)).fetchone()
                if root is None:
                    return 404, envelope | {"error": "unknown_root"}
                if arg("after") and not arg("at"):
                    return 400, envelope | {"error": "manifest_watermark_required"}
                if not root["complete"] or int(arg("at", head)) != head:
                    return 409, envelope | {"error": "manifest_unavailable_or_changed"}
                rows = [dict(row) for row in c.execute(
                    "SELECT path,size,mtime_ns FROM media WHERE root=? AND path>? ORDER BY path LIMIT ?", (rid, arg("after"), limit))]
                return 200, envelope | {"root": rid, "files": rows, "next": rows[-1]["path"] if rows else None}
            return 404, envelope | {"error": "unknown_endpoint"}

# Linux inotify: subscribe to each directory before scanning it.
IN_ATTRIB, IN_CLOSE_WRITE, IN_MOVED_FROM, IN_MOVED_TO = 4, 8, 0x40, 0x80
IN_CREATE, IN_DELETE, IN_DELETE_SELF, IN_MOVE_SELF = 0x100, 0x200, 0x400, 0x800
IN_UNMOUNT, IN_Q_OVERFLOW, IN_IGNORED, IN_ISDIR = 0x2000, 0x4000, 0x8000, 0x40000000
MASK = IN_ATTRIB | IN_CLOSE_WRITE | IN_MOVED_FROM | IN_MOVED_TO | IN_CREATE | IN_DELETE | IN_DELETE_SELF | IN_MOVE_SELF
class Watcher:
    def __init__(self):
        self.lib = ctypes.CDLL(None, use_errno=True)
        self.lib.inotify_init1.argtypes = [ctypes.c_int]
        self.lib.inotify_add_watch.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_uint32]
        self.lib.inotify_rm_watch.argtypes = [ctypes.c_int, ctypes.c_int]
        self.fd = self.lib.inotify_init1(os.O_NONBLOCK | os.O_CLOEXEC)
        if self.fd < 0:
            raise OSError(ctypes.get_errno(), "inotify_init1")
        self.paths = {}
        self.seen = set()
    def begin_scan(self):
        self.seen.clear()
    def finish_scan(self, rid):
        for wd, (owner, _) in list(self.paths.items()):
            if owner == rid and wd not in self.seen:
                self.paths.pop(wd, None)
                self.lib.inotify_rm_watch(self.fd, wd)
    def add(self, rid, path, relative):
        # IN_DONT_FOLLOW | IN_ONLYDIR prevents watching a substituted symlink.
        wd = self.lib.inotify_add_watch(self.fd, os.fsencode(path), MASK | 0x02000000 | 0x01000000)
        if wd < 0:
            raise OSError(ctypes.get_errno(), "inotify_add_watch")
        self.paths[wd] = (rid, relative)
        self.seen.add(wd)
    def read(self, timeout=1):
        if not select.select([self.fd], [], [], timeout)[0]:
            return []
        events = []
        for _ in range(16):
            try:
                data = os.read(self.fd, 65536)
            except BlockingIOError:
                break
            pos = 0
            while pos < len(data):
                wd, mask, cookie, length = struct.unpack_from("iIII", data, pos)
                pos += 16
                name = os.fsdecode(data[pos:pos+length].split(b"\0", 1)[0])
                pos += length
                location = self.paths.get(wd)
                if mask & IN_IGNORED:
                    self.paths.pop(wd, None)
                if mask & IN_Q_OVERFLOW:
                    events.append((None, "", mask))
                elif location:
                    rid, prefix = location
                    relative = f"{prefix}/{name}" if prefix and name else prefix or name
                    events.append((rid, relative, mask))
        return events
    def close(self):
        os.close(self.fd)

def make_handler(journal, token, admin=None):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass  # no path/token logging
        def do_GET(self):
            if admin is not None and admin.handle_get(self):
                return
            if not hmac.compare_digest(self.headers.get("Authorization", "").encode(), ("Bearer " + token).encode()):
                return self.reply(401, {"error": "unauthorized"})
            try:
                url = urlsplit(self.path)
                code, payload = journal.query(url.path, parse_qs(url.query, max_num_fields=12))
                self.reply(code, payload)
            except (ValueError, sqlite3.Error):
                self.reply(400, {"error": "invalid_request_or_busy"})
        def do_POST(self):
            if admin is None or not admin.handle_post(self):
                self.reply(404, {"error": "unknown_endpoint"})
        def reply(self, code, payload):
            data = json.dumps(payload, ensure_ascii=True, separators=(",", ":")).encode()
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Cache-Control", "no-store")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)
    return Handler

def digest(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()

def backup(db, config, destination):
    if not db.is_file():
        raise FileNotFoundError("Worker database not found")
    destination.mkdir(parents=True, exist_ok=True)
    name = "fmg-worker-" + time.strftime("%Y%m%d-%H%M%SZ", time.gmtime()) + "-" + uuid.uuid4().hex[:8] + ".zip"
    with tempfile.TemporaryDirectory(dir=destination) as tmp:
        tmp = Path(tmp)
        snap = tmp / "journal.sqlite"
        with contextlib.closing(connect(db)) as source, contextlib.closing(sqlite3.connect(snap)) as target:
            source.backup(target)
            if target.execute("PRAGMA integrity_check").fetchone()[0] != "ok":
                raise RuntimeError("Backup integrity failed")
        conf = tmp / "worker.json"
        shutil.copyfile(config, conf)
        manifest = {"format": 1, "files": {p.name: digest(p) for p in (snap, conf)}}
        archive = tmp / name
        with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as z:
            z.write(snap, snap.name)
            z.write(conf, conf.name)
            z.writestr("manifest.json", json.dumps(manifest))
        with archive.open("rb") as f:
            os.fsync(f.fileno())
        os.replace(archive, destination / name)
        fd = os.open(destination, os.O_DIRECTORY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)
    return destination / name

def restore(archive, target):
    # Never overwrite a running or existing worker state. Restore into a new
    # empty state directory, and rotate stream ID to invalidate old cursors.
    with locked_state(target):
        if any(p.name != ".lock" for p in target.iterdir()):
            raise RuntimeError("Restore requires a new empty state directory")
        with tempfile.TemporaryDirectory(dir=target) as tmp, zipfile.ZipFile(archive) as z:
            tmp = Path(tmp)
            if sorted(z.namelist()) != ["journal.sqlite", "manifest.json", "worker.json"]:
                raise ValueError("Unexpected archive members")
            manifest = json.loads(z.read("manifest.json"))
            if manifest.get("format") != 1 or set(manifest["files"]) != {"journal.sqlite", "worker.json"}:
                raise ValueError("Unsupported backup")
            for name, checksum in manifest["files"].items():
                with z.open(name) as source, (tmp / name).open("wb") as dest:
                    shutil.copyfileobj(source, dest)
                if digest(tmp / name) != checksum:
                    raise ValueError("Backup checksum mismatch")
            cfg = load_config(tmp / "worker.json")
            with contextlib.closing(connect(tmp / "journal.sqlite")) as c, c:
                if c.execute("PRAGMA integrity_check").fetchone()[0] != "ok":
                    raise ValueError("Backup database is corrupt")
                if {row["id"]: row["identity"] for row in c.execute("SELECT id,identity FROM roots")} != {r["id"]: r["marker"] for r in cfg["roots"]}:
                    raise ValueError("Backup root configuration does not match the database")
                if c.execute("UPDATE meta SET value=? WHERE key='stream'", (str(uuid.uuid4()),)).rowcount != 1:
                    raise ValueError("Backup has no stream identifier")
                c.execute("UPDATE roots SET complete=0,error='restored; reconciliation required'")
                c.commit()
                c.execute("PRAGMA wal_checkpoint(TRUNCATE)")
            os.replace(tmp / "journal.sqlite", target / "journal.sqlite")
            os.replace(tmp / "worker.json", target / "recovered-worker.json")
    return target

def serve(args, cfg):
    token = args.token_file.read_text(encoding="utf-8").strip()
    if len(token) < 32 or not token.isascii():
        raise ValueError("Token must be at least 32 ASCII characters")
    all_roots = {r["id"]: r for r in cfg["roots"]}
    roots = {rid: r for rid, r in all_roots.items() if r.get("enabled", True)}
    with locked_state(args.state):
        journal = Journal(args.state / "journal.sqlite", all_roots.values())
        for rid, root in all_roots.items():
            if rid not in roots:
                journal.gap(root, "disabled by administrator")
        for root in roots.values():
            journal.gap(root, "worker restarted; reconciliation required")
        watcher = Watcher()
        admin = None
        if args.admin_token_file and args.mount_catalog:
            from web_admin import Admin
            admin = Admin(args.config, args.admin_token_file, args.mount_catalog, journal, api_token=token)
        server = ThreadingHTTPServer((args.host, args.port), make_handler(journal, token, admin))
        if args.tls_cert and args.tls_key:
            context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            context.minimum_version = ssl.TLSVersion.TLSv1_2
            context.load_cert_chain(args.tls_cert, args.tls_key)
            server.socket = context.wrap_socket(server.socket, server_side=True)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        due = {rid: 0.0 for rid in roots}
        pending = set()
        interval = max(60, int(cfg.get("reconcile_seconds", 1800)))
        last_backup = 0
        if args.backup_dir:
            previous = list(args.backup_dir.glob("fmg-worker-*.zip"))
            last_backup = max((p.stat().st_mtime for p in previous), default=0)
        try:
            while True:
                if admin is not None and admin.reload.is_set():
                    return True
                now = time.monotonic()
                for rid in roots:
                    if now >= due[rid]:
                        watcher.begin_scan()
                        good = journal.scan(roots[rid], watcher.add)
                        if good:
                            watcher.finish_scan(rid)
                        due[rid] = time.monotonic() + (interval if good else 60)
                for rid, rel, mask in watcher.read(1):
                    if rid is None:
                        for key, root in roots.items():
                            journal.gap(root, "inotify overflow")
                            due[key] = 0
                    elif mask & (IN_ISDIR | IN_DELETE_SELF | IN_MOVE_SELF | IN_UNMOUNT | IN_IGNORED):
                        # Directory topology changed; reconcile and add new watches.
                        journal.gap(roots[rid], "directory topology changed")
                        due[rid] = min(due[rid], time.monotonic() + 2)
                    elif rel == ".fmg-root-id":
                        journal.gap(roots[rid], "root marker changed")
                        due[rid] = 0
                    elif supported(rel):
                        if mask & (IN_DELETE | IN_MOVED_FROM):
                            due[rid] = min(due[rid], time.monotonic() + 2)
                        elif mask & (IN_CLOSE_WRITE | IN_MOVED_TO | IN_ATTRIB):
                            pending.add((rid, rel))
                for rid, rel in pending:
                    if not journal.upsert(roots[rid], rel):
                        due[rid] = min(due[rid], time.monotonic() + 2)
                pending.clear()
                if admin is not None and admin.reload.is_set():
                    return True
                if args.backup_dir and time.time() - last_backup >= max(3600, int(cfg.get("backup_seconds", 86400))):
                    try:
                        with admin.lock if admin is not None else contextlib.nullcontext():
                            if admin is not None and admin.reload.is_set():
                                return True
                            LOG.info("Backup: %s", backup(journal.path, args.config, args.backup_dir).name)
                    except (OSError, sqlite3.Error, RuntimeError) as e:
                        LOG.error("Backup failed: %s", type(e).__name__)
                        last_backup = time.time() - max(3600, int(cfg.get("backup_seconds", 86400))) + 300
                    else:
                        last_backup = time.time()
        finally:
            server.shutdown()
            server.server_close()
            watcher.close()

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", type=Path, default=Path("/config/worker.json"))
    parser.add_argument("--state", type=Path, default=Path("/state"))
    sub = parser.add_subparsers(dest="command", required=True)
    run = sub.add_parser("serve")
    run.add_argument("--host", default="127.0.0.1")
    run.add_argument("--port", type=int, default=8766)
    run.add_argument("--token-file", type=Path, default=Path("/config/token"))
    run.add_argument("--backup-dir", type=Path)
    run.add_argument("--admin-token-file", type=Path)
    run.add_argument("--mount-catalog", type=Path)
    run.add_argument("--tls-cert", type=Path)
    run.add_argument("--tls-key", type=Path)
    b = sub.add_parser("backup")
    b.add_argument("--out", type=Path, required=True)
    r = sub.add_parser("restore")
    r.add_argument("--archive", type=Path, required=True)
    args = parser.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    if args.command == "restore":
        print(restore(args.archive, args.state))
    elif args.command == "backup":
        if not (args.state / "journal.sqlite").is_file():
            raise FileNotFoundError("Worker database not found")
        print(backup(args.state / "journal.sqlite", args.config, args.out))
    else:
        if bool(args.tls_cert) != bool(args.tls_key):
            parser.error("Both TLS cert and key are required")
        while serve(args, load_config(args.config)):
            LOG.info("Configuration updated; reopening worker")
if __name__ == "__main__":
    main()
