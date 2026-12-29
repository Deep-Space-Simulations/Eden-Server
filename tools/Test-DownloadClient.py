"""Offline regression tests for Download-Client.py. Run with python tools/Test-DownloadClient.py."""

import gzip
import hashlib
import io
import runpy
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

client = runpy.run_path(str(Path(__file__).with_name("Download-Client.py")))


def response(data):
    result = io.BytesIO(gzip.compress(data))
    result.status = 200
    result.getheader = lambda name: "gzip"
    result.length = len(result.getvalue())
    result.peek = lambda count: result.getvalue()[:count]
    return result


class DownloadTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name).resolve()
        self.connection = Mock(host=client["RESOURCES"])
        connection = patch("http.client.HTTPSConnection", return_value=self.connection)
        connection.start()
        self.addCleanup(connection.stop)
        self.files = dict(client["entries"](["res:/test,ab/ab_cd," + hashlib.md5(b"data").hexdigest() + ",4,0"]))
        self.path = self.root / "ResFiles/ab/ab_cd"

    @patch("time.sleep")
    def test_retry_resume_and_repair(self, sleep):
        self.connection.getresponse.side_effect = [OSError("interrupted"), response(b"data"), response(b"data")]
        client["download"](self.root, self.files)
        self.assertEqual(self.path.read_bytes(), b"data")
        sleep.assert_called_once()
        client["download"](self.root, self.files)
        self.assertEqual(self.connection.request.call_count, 2)
        self.path.write_bytes(b"oops")
        client["download"](self.root, self.files)
        self.assertEqual(self.path.read_bytes(), b"data")
        self.assertEqual(self.connection.request.call_count, 3)

    @patch("time.sleep")
    def test_failed_checksum_preserves_existing_file(self, sleep):
        self.path.parent.mkdir(parents=True)
        self.path.write_bytes(b"old")
        self.connection.getresponse.side_effect = lambda: response(b"oops")
        with self.assertRaisesRegex(RuntimeError, "checksum"):
            client["download"](self.root, self.files)
        self.assertEqual(self.path.read_bytes(), b"old")
        self.assertEqual(list(self.path.parent.iterdir()), [self.path])

    def test_paths_stay_inside_staging_folder(self):
        for row in ("app:/../bad,ab/ab_cd,0,1", "app:/test,../bad,0,1"):
            with self.assertRaises(ValueError):
                dict(client["entries"]([row], binary=True))


if __name__ == "__main__":
    unittest.main()
