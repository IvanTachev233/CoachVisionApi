"""The worker's calls against contracts/internal/worker-api/v1.json, over real HTTP."""

import json
import threading
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

import pytest
import requests
from jsonschema import Draft202012Validator

from vision_worker.jobs_api import JobsApi

CONTRACT = Path(__file__).resolve().parents[2] / "contracts" / "internal" / "worker-api"
SCHEMA = json.loads((CONTRACT / "v1.json").read_text())


def example(name):
    return json.loads((CONTRACT / "examples" / f"{name}.json").read_text())


def assert_is(definition, value):
    Draft202012Validator({**SCHEMA, "oneOf": [{"$ref": f"#/$defs/{definition}"}]}).validate(value)


@pytest.fixture
def server():
    class Handler(BaseHTTPRequestHandler):
        def do_POST(self):
            body = self.rfile.read(int(self.headers["Content-Length"]))
            self.server.calls.append((self.path, self.headers["Content-Type"], json.loads(body)))
            self.send_response(self.server.status)
            if self.server.status == 302:
                self.send_header("Location", "/elsewhere")
            self.end_headers()
            self.wfile.write(json.dumps(example("instruction-analyse")).encode())

        def log_message(self, *args):
            pass

    server = HTTPServer(("127.0.0.1", 0), Handler)
    server.calls, server.status = [], 200
    thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01})
    thread.start()
    yield server
    server.shutdown()
    thread.join()
    server.server_close()


@pytest.fixture
def api(server):
    with requests.Session() as session:
        yield JobsApi(f"http://127.0.0.1:{server.server_port}/", session)


def test_the_examples_match_the_schema():
    Draft202012Validator.check_schema(SCHEMA)
    assert_is("Arrived", example("arrived"))
    assert_is("Processing", example("processing"))
    assert_is("Failed", example("failed"))
    for name in ("analyse", "done", "discard", "unknown"):
        assert_is("Instruction", example(f"instruction-{name}"))


def test_each_call_sends_what_the_schema_says_and_returns_the_answer(server, api):
    name = example("arrived")["object"]
    raw_output = json.loads((CONTRACT.parent / "raw-output" / "examples" / "three-frames.json").read_text())

    answers = [
        api.arrived(name),
        api.processing(name, example("processing")["video"]),
        api.failed(name, "video_unreadable"),
        api.analysed(name, json.dumps(raw_output).encode()),
    ]

    assert answers == [example("instruction-analyse")] * 4
    assert server.calls == [
        ("/internal/worker/arrived", "application/json", example("arrived")),
        ("/internal/worker/processing", "application/json", example("processing")),
        ("/internal/worker/outcome", "application/json", example("failed")),
        ("/internal/worker/outcome", "application/json", {"object": name, "rawOutput": raw_output}),
    ]
    assert_is("Analysed", server.calls[3][2])


@pytest.mark.parametrize("status", [204, 302, 400, 401, 404, 500])
def test_any_answer_but_200_is_an_error(server, api, status):
    # A 404 is an API from before these calls, not a job that doesn't exist.
    server.status = status
    with pytest.raises(RuntimeError, match=str(status)):
        api.arrived("tenant/x")
    assert len(server.calls) == 1
