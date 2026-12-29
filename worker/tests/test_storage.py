"""vision_worker.storage with the real Cloud Storage client, against a local server that answers as Google's."""

import base64
import json
import threading
from http.server import BaseHTTPRequestHandler, HTTPServer
from urllib.parse import unquote

import pytest
from google.cloud import storage
from google_crc32c import value as crc32c

from vision_worker.storage import Bucket

NAME = "tenant/t/subject/s/job/j/playback.mp4"


def checksum(content):
    return base64.b64encode(crc32c(content).to_bytes(4, "big")).decode()


class CloudStorage(BaseHTTPRequestHandler):
    """The few calls of the JSON API the worker makes, for one bucket."""

    def _answer(self, status, body=b"{}", headers=()):
        self.send_response(status)
        for name, value in headers:
            self.send_header(name, value)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _name(self):
        return unquote(self.path.partition("?")[0].split("/o/")[1])

    def do_POST(self):
        body = self.rfile.read(int(self.headers["Content-Length"]))
        separator = b"--" + self.headers["Content-Type"].split("boundary=")[1].strip('"').encode()
        _, about, content, _ = body.split(separator)
        about = json.loads(about.split(b"\r\n\r\n", 1)[1])
        if "ifGenerationMatch=0" in self.path and about["name"] in self.server.objects:
            return self._answer(412)
        content = content.split(b"\r\n\r\n", 1)[1][: -len(b"\r\n")]
        self.server.objects[about["name"]] = content
        return self._answer(200, json.dumps({**about, "crc32c": checksum(content)}).encode())

    def do_GET(self):
        if "/o/" not in self.path:
            # The client asks about the bucket itself, which the worker's identity may not.
            self.server.refused.append(self.path)
            return self._answer(403)
        content = self.server.objects.get(self._name())
        if content is None:
            return self._answer(404)
        return self._answer(200, content, [("X-Goog-Hash", f"crc32c={checksum(content)}")])

    def do_DELETE(self):
        if self.server.objects.pop(self._name(), None) is None:
            return self._answer(404)
        return self._answer(204, b"")

    def log_message(self, *args):
        pass


@pytest.fixture
def cloud():
    server = HTTPServer(("127.0.0.1", 0), CloudStorage)
    server.objects, server.refused = {}, []
    thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01})
    thread.start()
    yield server
    server.shutdown()
    thread.join()
    server.server_close()


@pytest.fixture
def bucket(cloud, monkeypatch):
    # The client's own setting for a local server: it then signs in nowhere.
    monkeypatch.setenv("STORAGE_EMULATOR_HOST", f"http://127.0.0.1:{cloud.server_port}")
    return Bucket(storage.Client(project="vision-test"), "vision-test-clips")


def test_an_object_is_stored_once_and_read_back(bucket, cloud, tmp_path):
    (tmp_path / "first").write_bytes(b"first")
    (tmp_path / "second").write_bytes(b"second")

    assert bucket.create(NAME, tmp_path / "first", "video/mp4") is True
    assert bucket.create(NAME, tmp_path / "second", "video/mp4") is False

    assert cloud.objects == {NAME: b"first"}
    assert bucket.read(NAME) == b"first"
    assert bucket.download(NAME, tmp_path / "copy") is True
    assert (tmp_path / "copy").read_bytes() == b"first"


def test_a_missing_object_is_said_so_and_deleting_it_is_fine(bucket, tmp_path):
    assert bucket.read(NAME) is None
    assert bucket.download(NAME, tmp_path / "copy") is False
    bucket.delete(NAME)


def test_delete_deletes(bucket, cloud):
    cloud.objects[NAME] = b"x"
    bucket.delete(NAME)
    assert cloud.objects == {}
