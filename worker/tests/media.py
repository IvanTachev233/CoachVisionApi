"""Stand-ins for the buckets and the API, with the behaviour the worker relies on, and test videos."""

import json
import os
import shutil
import subprocess
from pathlib import Path

import cv2
import numpy as np
import pytest

FFMPEG = shutil.which("ffmpeg") is not None and shutil.which("ffprobe") is not None
if not FFMPEG and os.environ.get("CI"):
    raise RuntimeError("ffmpeg is missing: the worker's main tests would be skipped")
needs_ffmpeg = pytest.mark.skipif(not FFMPEG, reason="ffmpeg is not installed")

FOLDER = "tenant/0f8fad5b-d9cb-469f-a165-70867728950e/subject/sub_7f3c9a12/job/job_01JC8YX4D2F7H1K9M3P5Q8S0TV/"
ORIGINAL = FOLDER + "original"
RENDITION = FOLDER + "playback.mp4"
RAW_OUTPUT = FOLDER + "raw-output.json"


class FakeBucket:
    """A bucket whose objects are never replaced (`vision_worker.storage.Bucket`)."""

    def __init__(self):
        self.objects = {}

    def download(self, name, path):
        if name not in self.objects:
            return False
        Path(path).write_bytes(self.objects[name])
        return True

    def read(self, name):
        return self.objects.get(name)

    def create(self, name, path, content_type):
        if name in self.objects:
            return False
        self.objects[name] = Path(path).read_bytes()
        return True

    def delete(self, name):
        self.objects.pop(name, None)


class FakeApi:
    """The API's side of contracts/internal/worker-api, for one job."""

    def __init__(self, status="awaiting_upload", max_clip_length_s=60):
        self.status = status
        self.max_clip_length_s = max_clip_length_s
        self.video = None
        self.outcomes = []
        self.calls = []
        self.fail_next = []  # names of calls that go wrong once

    def _answer(self, call):
        self.calls.append(call)
        if call in self.fail_next:
            self.fail_next.remove(call)
            raise ConnectionError(f"the API is down (test, {call})")

    def _instruction(self):
        if self.status is None:
            return {"action": "unknown"}
        action = {"completed": "done", "failed": "discard"}.get(self.status, "analyse")
        return {
            "action": action,
            "job": {
                "id": "job_01JC8YX4D2F7H1K9M3P5Q8S0TV",
                "lift": "squat",
                "renditionObject": RENDITION,
                "rawOutputObject": RAW_OUTPUT,
                "maxClipLengthSeconds": self.max_clip_length_s,
            },
        }

    def arrived(self, object_name):
        self._answer("arrived")
        assert object_name == ORIGINAL
        if self.status == "awaiting_upload":
            self.status = "queued"
        return self._instruction()

    def processing(self, object_name, video):
        self._answer("processing")
        self.video = video
        if self.status in ("queued", "processing"):
            self.status = "failed" if video["durationS"] > self.max_clip_length_s else "processing"
        return self._instruction()

    def analysed(self, object_name, raw_output):
        self._answer("analysed")
        if self.status in ("queued", "processing"):
            self.status = "completed"
            self.outcomes.append(json.loads(raw_output))
        return self._instruction()

    def failed(self, object_name, reason):
        self._answer("failed")
        if self.status in ("queued", "processing"):
            self.status = "failed"
            self.outcomes.append(reason)
        return self._instruction()


def ffmpeg(*arguments):
    subprocess.run(["ffmpeg", "-y", "-v", "error", *map(str, arguments)], check=True)


def ffprobe(path):
    result = subprocess.run(
        ["ffprobe", "-v", "error", "-show_streams", "-show_format", "-of", "json", str(path)],
        check=True,
        capture_output=True,
        text=True,
    )
    return json.loads(result.stdout)


def frame_times(path):
    """Every frame's time as the worker reads it."""
    capture = cv2.VideoCapture(str(path), cv2.CAP_FFMPEG)
    times = []
    while capture.grab():
        times.append(capture.get(cv2.CAP_PROP_POS_MSEC) / 1000.0)
    capture.release()
    return np.array(times)
