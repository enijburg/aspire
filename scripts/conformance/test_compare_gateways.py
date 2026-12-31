import argparse
import http.server
import json
import ssl
import subprocess
import tempfile
import threading
import unittest
from pathlib import Path
from compare_gateways import MANIFESTS, compare, endpoint, observe, passed


class Fixture(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(403 if self.headers.get("X-Synthetic-Waf") else 200)
        self.send_header("X-Synthetic-Contract", "local")
        self.end_headers()

    def do_POST(self):
        data = self.rfile.read(int(self.headers["Content-Length"]))
        self.send_response(200)
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *_):
        pass


class ConformanceTests(unittest.TestCase):
    def test_manifest_and_origin_validation(self):
        for manifest in MANIFESTS.values():
            cases = json.loads(manifest.read_text())
            self.assertTrue(cases)
            self.assertEqual(len(cases), len({case["name"] for case in cases}))
            self.assertTrue(all(case["name"].startswith("synthetic-") and case["path"].startswith("/")
                                for case in cases))
        self.assertEqual(("localhost", 8443), endpoint("https://localhost:8443"))
        for invalid in ("http://localhost", "https://user:pass@localhost", "https://@localhost", "https://localhost/path", "https://localhost:0", "https://localhost:999999"):
            with self.assertRaises(argparse.ArgumentTypeError):
                endpoint(invalid)
        self.assertFalse(passed({"status": 200}, {"error": "CertificateVerificationFailed"}))

    def test_real_local_tls_fixture_and_byte_preservation(self):
        with tempfile.TemporaryDirectory() as work:
            cert, key = str(Path(work) / "cert.pem"), str(Path(work) / "key.pem")
            subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                            "-subj", "/CN=localhost", "-addext", "subjectAltName=DNS:localhost",
                            "-keyout", key, "-out", cert], check=True, stdout=subprocess.DEVNULL,
                           stderr=subprocess.DEVNULL)
            with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Fixture) as server:
                tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
                tls.load_cert_chain(cert, key)
                server.socket = tls.wrap_socket(server.socket, server_side=True)
                worker = threading.Thread(target=server.serve_forever, daemon=True)
                worker.start()
                try:
                    origin = ("localhost", server.server_port)
                    cases = [
                        {"name":"synthetic-ready","method":"GET","path":"/ready","status":200,
                         "expectedHeaders":{"X-Synthetic-Contract":"local"}},
                        {"name":"synthetic-denied","method":"GET","path":"/ready","headers":{"X-Synthetic-Waf":"synthetic-block"},"status":403},
                        {"name":"synthetic-echo","method":"POST","path":"/synthetic-body","body":"synthetic+value","expectedBody":"synthetic+value","status":200},
                    ]
                    result = compare(cases, origin, origin, (cert, None, None), (cert, None, None))
                    self.assertTrue(all(row["passed"] for row in result))
                    local_only = compare(cases, origin, None, (cert, None, None), (None, None, None))
                    self.assertTrue(all(row["passed"] and "azure" not in row for row in local_only))
                    cases[0]["expectedHeaders"]["X-Synthetic-Contract"] = "synthetic-wrong"
                    mismatch = compare(cases[:1], origin, None, (cert, None, None), (None, None, None))[0]
                    self.assertFalse(mismatch["passed"])
                    self.assertFalse(mismatch["simulator"]["headersMatch"])
                    self.assertNotIn("synthetic-wrong", json.dumps(mismatch))
                    cases[0]["expectedHeaders"]["X-Synthetic-Contract"] = "local"
                    cases[0]["status"] = 403
                    self.assertFalse(compare(cases[:1], origin, origin, (cert, None, None), (cert, None, None))[0]["passed"])
                    self.assertEqual({"error": "CertificateVerificationFailed"},
                                     observe(origin, None, None, None, cases[0]))
                finally:
                    server.shutdown()
                    worker.join()


if __name__ == "__main__":
    unittest.main()
