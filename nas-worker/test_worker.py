import contextlib
import json
import os
import sqlite3
import tempfile
import threading
import time
import unittest
import urllib.error
import urllib.request
from pathlib import Path
from http.server import ThreadingHTTPServer
import worker

class WorkerTest(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.base = Path(self.temp.name)
        self.media = self.base / "media"
        self.media.mkdir()
        (self.media / ".fmg-root-id").write_text("test-marker")
        self.root = {"id": "test", "path": str(self.media), "marker": "test-marker"}
        self.config = self.base / "worker.json"
        self.config.write_text(json.dumps({"roots": [self.root]}))
        self.journal = worker.Journal(self.base / "db.sqlite", [self.root])
    def tearDown(self):
        self.temp.cleanup()
    def status(self):
        return self.journal.query("/v1/status", {})[1]
    def event(self, after=0):
        return self.journal.query("/v1/events", {"stream":[self.status()["stream"]], "after":[str(after)]})[1]
    def test_scan_changes_and_gap(self):
        (self.media / "one.jpg").write_bytes(b"photo")
        (self.media / "frag.TS").write_bytes(b"frag")
        (self.media / "sub").mkdir()
        (self.media / "sub" / "two.m2ts").write_bytes(b"video")
        (self.media / "link").symlink_to(self.base, target_is_directory=True)
        self.assertTrue(self.journal.scan(self.root))
        s = self.status()
        self.assertEqual(s["roots"][0]["count"], 2)
        self.assertTrue(self.journal.scan(self.root))
        self.assertEqual(self.status()["head"], s["head"])
        (self.media / "one.jpg").write_bytes(b"longer photo")
        self.assertTrue(self.journal.upsert(self.root, "one.jpg"))
        (self.media / "sub" / "two.m2ts").rename(self.media / "sub" / "three.mp4")
        self.assertTrue(self.journal.scan(self.root))
        self.assertEqual({e["op"] for e in self.event(s["head"])["events"]}, {"upsert", "delete"})
        (self.media / ".fmg-root-id").unlink()
        (self.media / "one.jpg").unlink()
        self.assertFalse(self.journal.scan(self.root))
        self.assertEqual(self.status()["roots"][0]["count"], 2)
        self.assertEqual(self.status()["roots"][0]["complete"], 0)
    def test_manifest_and_backup_restore(self):
        (self.media / "photo.jpg").write_bytes(b"a")
        self.journal.scan(self.root)
        old = self.status()
        query = {"stream":[old["stream"]], "root":["test"], "at":[str(old["head"])]}
        self.assertEqual(self.journal.query("/v1/manifest", query)[0], 200)
        archive = worker.backup(self.journal.path, self.config, self.base / "backups")
        (self.media / "new.jpg").write_bytes(b"b")
        self.journal.upsert(self.root, "new.jpg")
        self.assertEqual(self.journal.query("/v1/manifest", query)[0], 409)
        restored = self.base / "restored"
        worker.restore(archive, restored)
        db = worker.Journal(restored / "journal.sqlite", [self.root])
        s = db.query("/v1/status", {})[1]
        self.assertNotEqual(s["stream"], old["stream"])
        self.assertEqual(s["roots"][0]["count"], 1)
        self.assertEqual(s["roots"][0]["complete"], 0)
        self.assertEqual(db.query("/v1/events", {"stream":[old["stream"]]})[0], 409)
        self.assertTrue(db.scan(self.root))
        self.assertEqual(db.query("/v1/status", {})[1]["roots"][0]["count"], 2)
        with self.assertRaises(RuntimeError):
            worker.restore(archive, restored)
    def test_actual_inotify_and_http(self):
        watcher = worker.Watcher()
        try:
            self.journal.scan(self.root, watcher.add)
            (self.media / "new.mp4").write_bytes(b"video")
            events = watcher.read(2)
            self.assertTrue(any(rel == "new.mp4" and mask & worker.IN_CLOSE_WRITE for _,rel,mask in events), events)
            self.assertTrue(self.journal.upsert(self.root, "new.mp4"))
        finally:
            watcher.close()
        token = "test-token-" + "x"*32
        server = ThreadingHTTPServer(("127.0.0.1", 0), worker.make_handler(self.journal, token))
        thread = threading.Thread(target=server.serve_forever)
        thread.start()
        try:
            url = f"http://127.0.0.1:{server.server_port}/v1/status"
            with self.assertRaises(urllib.error.HTTPError) as e:
                urllib.request.urlopen(url)
            self.assertEqual(e.exception.code, 401)
            with urllib.request.urlopen(urllib.request.Request(url, headers={"Authorization":"Bearer "+token})) as result:
                self.assertEqual(json.load(result)["roots"][0]["count"], 1)
        finally:
            server.shutdown()
            server.server_close()
            thread.join()
    def test_state_lock(self):
        with worker.locked_state(self.base / "locked"):
            with self.assertRaises(RuntimeError):
                with worker.locked_state(self.base / "locked"):
                    pass

if __name__ == "__main__":
    unittest.main()
