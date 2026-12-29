"""One upload from its message to its result.

A message can come twice, and any step can fail, so each try asks the API where the job stands and
goes on from what is already stored: the rendition, then the raw output. The API makes the result
only once per job, whatever the worker sends it.
"""

import json
import logging
import subprocess
import tempfile
import threading
import time
from contextlib import contextmanager
from dataclasses import dataclass
from pathlib import Path
from typing import Any

from vision_worker.transcode import VideoUnreadable, probe, transcode

# The queue sends a message again after 10 minutes without an answer (`ack_deadline_seconds`).
WAIT_FOR_TURN_S = 540

logger = logging.getLogger(__name__)


class Busy(Exception):
    """The turn didn't come in time; the message has to come back."""

    def __init__(self, same_video):
        super().__init__()
        self.same_video = same_video  # another delivery of this very message is at work on it


@dataclass(frozen=True)
class Media:
    """The three media buckets (`storage.Bucket`)."""

    uploads: Any
    clips: Any
    output: Any


class JobRunner:
    """`analyse_clip(path, job)` returns the raw-output document of the video at `path`."""

    def __init__(self, api, media, analyse_clip):
        self._api = api
        self._media = media
        self._analyse_clip = analyse_clip
        # The machine has the memory for one video, so the others wait here.
        self._one_at_a_time = threading.Lock()
        self._working_on = None
        self.wait_s = WAIT_FOR_TURN_S

    def handle(self, object_name):
        """Returns once the message needs no other try; raises when it does."""
        # Asked before the wait as well: a job that is waiting here must not expire as never uploaded.
        if self._settled(object_name, self._api.arrived(object_name)):
            return
        with self._turn(object_name):
            answer = self._api.arrived(object_name)
            if self._settled(object_name, answer):
                return
            job = answer["job"]
            with tempfile.TemporaryDirectory() as folder:
                try:
                    answer = self._process(object_name, job, Path(folder))
                except VideoUnreadable as error:
                    logger.warning("video unreadable", extra={"fields": {"jobId": job["id"], "why": str(error)}})
                    answer = self._api.failed(object_name, "video_unreadable")
                except subprocess.TimeoutExpired as error:
                    # It would take as long again, and hold up every other video each time.
                    logger.error("video took too long", extra={"fields": {"jobId": job["id"], "why": str(error)}})
                    answer = self._api.failed(object_name, "processing_error")
            if answer["action"] == "unknown":
                # Deleted while it was worked on: what this try stored has to go too.
                self._media.uploads.delete(object_name)
                self._media.clips.delete(job["renditionObject"])
                self._media.output.delete(job["rawOutputObject"])
            if not self._settled(object_name, answer):
                raise RuntimeError("the job is still open after its outcome")

    def give_up(self, object_name):
        """Fails the job after the last try, so that whoever sent the video hears of it."""
        self._settled(object_name, self._api.failed(object_name, "processing_error"))

    @contextmanager
    def _turn(self, object_name):
        if not self._one_at_a_time.acquire(timeout=self.wait_s):
            raise Busy(same_video=self._working_on == object_name)
        try:
            self._working_on = object_name
            yield
        finally:
            self._working_on = None
            self._one_at_a_time.release()

    def _settled(self, object_name, answer):
        """Tidies up after a job that is over; False when there is work to do."""
        action = answer["action"]
        if action == "analyse":
            return False
        if action == "unknown":
            logger.warning("upload of no known job", extra={"fields": {"object": object_name}})
            return True
        job = answer["job"]
        self._media.uploads.delete(object_name)
        if action == "discard":
            # The rendition stays if there is one: it may be the user's only copy.
            self._media.output.delete(job["rawOutputObject"])
        logger.info("job over", extra={"fields": {"jobId": job["id"], "action": action}})
        return True

    def _process(self, object_name, job, folder):
        """The API's answer to the outcome, or its refusal of the video on the way."""
        raw_output = self._media.output.read(job["rawOutputObject"])
        if raw_output is None:
            rendition = folder / "playback.mp4"
            if not self._media.clips.download(job["renditionObject"], rendition):
                refusal = self._make_rendition(object_name, job, folder, rendition)
                if refusal is not None:
                    return refusal
            # From here on the rendition is the job's video.
            self._media.uploads.delete(object_name)
            raw_output = self._analyse(job, folder, rendition)
        return self._api.analysed(object_name, raw_output)

    def _make_rendition(self, object_name, job, folder, rendition):
        """Leaves the job's rendition at `rendition`; returns the API's answer if there will be none."""
        original = folder / "original"
        if not self._media.uploads.download(object_name, original):
            if self._media.clips.download(job["renditionObject"], rendition):
                return None  # another try made it in the meantime
            logger.error("no video is stored for the job", extra={"fields": {"jobId": job["id"]}})
            return self._api.failed(object_name, "processing_error")

        found = probe(original)
        answer = self._api.processing(object_name, found.as_json())
        if answer["action"] != "analyse":
            return answer

        started = time.perf_counter()
        size = original.stat().st_size
        transcode(original, rendition, found, job["maxClipLengthSeconds"])
        original.unlink()  # files here take memory on Cloud Run
        logger.info(
            "transcoded",
            extra={
                "fields": {
                    "jobId": job["id"],
                    "seconds": round(time.perf_counter() - started, 1),
                    "videoSeconds": round(found.duration_s, 1),
                    "originalBytes": size,
                    "renditionBytes": rendition.stat().st_size,
                }
            },
        )
        if not self._media.clips.create(job["renditionObject"], rendition, "video/mp4"):
            # Another try was first. Its copy is the one that is played, so it is the one to analyse.
            self._media.clips.download(job["renditionObject"], rendition)
        return None

    def _analyse(self, job, folder, rendition):
        started = time.perf_counter()
        document = self._analyse_clip(rendition, job)
        raw_output = json.dumps(document, separators=(",", ":")).encode()
        logger.info(
            "analysed",
            extra={
                "fields": {
                    "jobId": job["id"],
                    "seconds": round(time.perf_counter() - started, 1),
                    "videoSeconds": round(document["video"]["durationS"], 1),
                    "barDetector": document["worker"]["barDetector"],
                }
            },
        )
        path = folder / "raw-output.json"
        path.write_bytes(raw_output)
        if not self._media.output.create(job["rawOutputObject"], path, "application/json"):
            return self._media.output.read(job["rawOutputObject"])
        return raw_output
