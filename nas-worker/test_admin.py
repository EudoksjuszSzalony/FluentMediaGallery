import json
import tempfile
import threading
import unittest
import urllib.request
import urllib.error
from pathlib import Path
from http.server import ThreadingHTTPServer
import worker
from web_admin import Admin

class AdminTests(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory()
        self.base=Path(self.temp.name)
        self.media=self.base/"media"
        self.media.mkdir()
        (self.media/".fmg-root-id").write_text("parent-id")
        self.roots=[{"id":"photos","path":str(self.media),"marker":"parent-id","enabled":True}]
        self.cfg=self.base/"worker.json"
        self.cfg.write_text(json.dumps({"roots":self.roots}))
        self.token=self.base/"admin-token"
        self.secret="admin-"+("a"*32)
        self.token.write_text(self.secret)
        self.catalog=self.base/"mounts.json"
        self.catalog.write_text(json.dumps({"mounts":[{"path":str(self.media),"label":"media"}]}))
        self.journal=worker.Journal(self.base/"db.sqlite",self.roots)
        (self.media/"test.jpg").write_bytes(b"test")
        self.assertTrue(self.journal.scan(self.roots[0]))
        self.admin=Admin(self.cfg,self.token,self.catalog,self.journal,api_token='api-secret')
    def tearDown(self):
        self.temp.cleanup()
    def test_toggle_preserves_identity_and_database(self):
        self.admin.apply({"action":"toggle","id":"photos","enabled":False})
        cfg=worker.load_config(self.cfg)
        self.assertFalse(cfg["roots"][0]["enabled"])
        self.assertTrue(self.admin.reload.is_set())
        self.assertEqual(self.journal.query("/v1/status",{})[1]["roots"][0]["count"],1)
        with self.assertRaises(RuntimeError):
            self.admin.apply({"action":"toggle","id":"photos","enabled":True})
    def test_add_and_path_validation(self):
        with self.assertRaises(ValueError):
            self.admin.apply({"action":"add","id":"outside","path":str(self.base)})
        sub=self.media/"sub"
        sub.mkdir()
        (sub/".fmg-root-id").write_text("child-id")
        with self.assertRaises(ValueError):
            self.admin.apply({"action":"add","id":"child","path":str(sub)})
        self.assertEqual(len(worker.load_config(self.cfg)["roots"]),1)
        self.admin.apply({"action":"toggle","id":"photos","enabled":False})
        admin=Admin(self.cfg,self.token,self.catalog,self.journal)
        admin.apply({"action":"add","id":"child","path":str(sub)})
        self.assertEqual(len(worker.load_config(self.cfg)["roots"]),2)
        worker.Journal(self.journal.path,worker.load_config(self.cfg)["roots"])
    def test_http_separate_auth(self):
        server=ThreadingHTTPServer(("127.0.0.1",0),worker.make_handler(self.journal,"api-secret",self.admin))
        t=threading.Thread(target=server.serve_forever)
        t.start()
        url=f"http://127.0.0.1:{server.server_port}"
        try:
            self.assertIn(b"FluentMediaGallery",urllib.request.urlopen(url+"/").read())
            for key in ("api-secret",""):
                with self.assertRaises(urllib.error.HTTPError) as e:
                    urllib.request.urlopen(urllib.request.Request(url+"/admin/config",headers={"Authorization":"Bearer "+key}))
                self.assertEqual(e.exception.code,401)
            with urllib.request.urlopen(urllib.request.Request(url+"/admin/config",headers={"Authorization":"Bearer "+self.secret})) as r:
                self.assertEqual(json.load(r)["status"]["roots"][0]["count"],1)
            req=urllib.request.Request(url+"/admin/config",data=b'{"action":"intervals","reconcile_seconds":120,"backup_seconds":3600}',headers={"Authorization":"Bearer "+self.secret,"Content-Type":"application/json"})
            with urllib.request.urlopen(req) as r:
                self.assertEqual(r.status,202)
            self.assertEqual(worker.load_config(self.cfg)["reconcile_seconds"],120)
        finally:
            server.shutdown(); server.server_close(); t.join()


    def test_remembered_session_and_key_auth(self):
        server=ThreadingHTTPServer(("127.0.0.1",0),worker.make_handler(self.journal,"api-secret",self.admin))
        t=threading.Thread(target=server.serve_forever)
        t.start()
        url=f"http://127.0.0.1:{server.server_port}"
        try:
            def post(path, headers, body=b'{}'):
                return urllib.request.urlopen(urllib.request.Request(url+path,data=body,
                    headers={"Content-Type":"application/json",**headers}))
            with self.assertRaises(urllib.error.HTTPError) as e:
                urllib.request.urlopen(url+"/admin/keys")
            self.assertEqual(e.exception.code,401)
            with self.assertRaises(urllib.error.HTTPError) as e:
                urllib.request.urlopen(urllib.request.Request(url+"/admin/keys",headers={"Authorization":"Bearer api-secret"}))
            self.assertEqual(e.exception.code,401)
            with self.assertRaises(urllib.error.HTTPError) as e:
                post("/admin/login",{"Authorization":"Bearer "+self.secret,"Origin":"http://evil.example"},b'{"remember":true}')
            self.assertEqual(e.exception.code,403)
            with post("/admin/login",{"Authorization":"Bearer "+self.secret,"Origin":url},b'{"remember":true}') as r:
                cookie=r.headers["Set-Cookie"]
                self.assertIn("HttpOnly",cookie)
                self.assertIn("SameSite=Strict",cookie)
                self.assertIn("Max-Age=2592000",cookie)
                self.assertNotIn(self.secret,cookie)
            headers={"Cookie":cookie.split(";",1)[0]}
            with urllib.request.urlopen(urllib.request.Request(url+"/admin/config",headers=headers)) as r:
                self.assertNotIn("api_token",json.load(r))
            with urllib.request.urlopen(urllib.request.Request(url+"/admin/keys",headers=headers)) as r:
                self.assertEqual(json.load(r)["api_token"],"api-secret")
            with self.assertRaises(urllib.error.HTTPError) as e:
                urllib.request.urlopen(urllib.request.Request(url+"/v1/status",headers=headers))
            self.assertEqual(e.exception.code,401)
            with self.assertRaises(urllib.error.HTTPError) as e:
                post("/admin/config",headers,b'{"action":"toggle","id":"photos","enabled":false}')
            self.assertEqual(e.exception.code,403)
            with post("/admin/logout",{**headers,"Origin":url}) as r:
                self.assertIn("Max-Age=0",r.headers["Set-Cookie"])
            with self.assertRaises(urllib.error.HTTPError) as e:
                urllib.request.urlopen(urllib.request.Request(url+"/admin/config",headers={"Cookie":headers["Cookie"]+"bad"}))
            self.assertEqual(e.exception.code,401)
        finally:
            server.shutdown(); server.server_close(); t.join()

if __name__=="__main__": unittest.main()
