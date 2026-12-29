"""An upload's message from start to end: POST /pubsub/uploads, with the buckets and the API faked."""

import base64
import json
import subprocess
import threading
import time

import pytest
from conftest import FakePose, fake_pose, squat_scenes, write_clip
from fastapi.testclient import TestClient
from media import ORIGINAL, RAW_OUTPUT, RENDITION, FakeApi, FakeBucket, ffprobe, needs_ffmpeg

from vision_worker import jobs, service
from vision_worker.jobs import JobRunner, Media
from vision_worker.pipeline import analyse
from vision_worker.video import VideoReader

FRAMES = 60


def envelope(name=ORIGINAL, attempt=None):
    data = base64.b64encode(json.dumps({"bucket": "vision-test-uploads", "name": name}).encode()).decode()
    body = {
        "message": {"data": data, "messageId": "1", "attributes": {"eventType": "OBJECT_FINALIZE"}},
        "subscription": "projects/vision-test/subscriptions/vision-uploads-worker",
    }
    if attempt is not None:
        body["deliveryAttempt"] = attempt
    return body


class Worker:
    """The service over faked surroundings; `runs` counts the analyses."""

    def __init__(self, centres):
        self.api = FakeApi()
        self.media = Media(uploads=FakeBucket(), clips=FakeBucket(), output=FakeBucket())
        self.runs = 0
        self.fail_runs = 0
        self.before_analysis = lambda: None
        self._centres = centres
        self.runner = JobRunner(self.api, self.media, self._analyse)
        self.client = TestClient(
            service.create_app(load_pose_model=lambda: "pose@test", make_runner=lambda: self.runner)
        )

    def _analyse(self, path, job):
        self.runs += 1
        self.before_analysis()
        if self.fail_runs:
            self.fail_runs -= 1
            raise RuntimeError("analysis broke (test)")
        poses = FakePose([fake_pose(centre, i) for i, centre in enumerate(self._centres)])
        with VideoReader(path) as reader:
            return analyse(reader, poses, job_id=job["id"], pose_model="pose@test", lift=job["lift"])

    def push(self, **kwargs):
        with self.client as client:
            return client.post("/pubsub/uploads", json=envelope(**kwargs)).status_code

    @property
    def stored(self):
        return {name for b in (self.media.uploads, self.media.clips, self.media.output) for name in b.objects}


@pytest.fixture(scope="module")
def clip(tmp_path_factory):
    frames, centres = squat_scenes(320, 480, FRAMES, 40)
    path = write_clip(tmp_path_factory.mktemp("clip") / "original.mp4", frames)
    return path.read_bytes(), centres


@pytest.fixture
def worker(clip):
    video, centres = clip
    worker = Worker(centres)
    worker.media.uploads.objects[ORIGINAL] = video
    return worker


@needs_ffmpeg
def test_an_upload_ends_as_a_result_with_the_original_gone_and_the_rendition_kept(
    worker, tmp_path, raw_output_validator
):
    assert worker.push() == 204

    assert worker.api.status == "completed"
    assert worker.stored == {RENDITION, RAW_OUTPUT}
    (tmp_path / "playback.mp4").write_bytes(worker.media.clips.objects[RENDITION])
    assert [s["codec_name"] for s in ffprobe(tmp_path / "playback.mp4")["streams"]] == ["h264"]
    (sent,) = worker.api.outcomes
    raw_output_validator.validate(sent)
    assert sent == json.loads(worker.media.output.objects[RAW_OUTPUT])
    assert sent["video"]["frameCount"] == FRAMES
    assert worker.api.video == {"durationS": pytest.approx(2.0), "frameRate": 30, "width": 320, "height": 480}


@needs_ffmpeg
def test_a_repeated_message_gives_no_second_result(worker):
    assert worker.push() == 204
    before = dict(worker.media.clips.objects), dict(worker.media.output.objects)

    assert worker.push() == 204

    assert len(worker.api.outcomes) == 1
    assert worker.runs == 1
    assert (worker.media.clips.objects, worker.media.output.objects) == before


@needs_ffmpeg
def test_two_deliveries_at_once_give_one_result(worker):
    def until_the_other_waits():
        end = time.monotonic() + 10
        while worker.api.calls.count("arrived") < 3 and time.monotonic() < end:
            time.sleep(0.01)

    worker.before_analysis = until_the_other_waits
    answers = []
    with worker.client as client:
        threads = [
            threading.Thread(target=lambda: answers.append(client.post("/pubsub/uploads", json=envelope()).status_code))
            for _ in range(2)
        ]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join()

    assert answers == [204, 204]
    assert (len(worker.api.outcomes), worker.runs) == (1, 1)
    # The second asks once more when its turn comes, and then has nothing to do.
    assert worker.api.calls[-2:] == ["analysed", "arrived"]
    assert sorted(worker.api.calls) == ["analysed", *["arrived"] * 4, "processing"]


@needs_ffmpeg
@pytest.mark.parametrize("content", [b"\x00" * 4096, b"not a video", b""])
def test_a_corrupt_file_ends_as_failed_with_a_reason_and_is_not_tried_again(worker, content):
    worker.media.uploads.objects[ORIGINAL] = content

    assert worker.push() == 204  # accepted, so Pub/Sub doesn't send it again

    assert worker.api.status == "failed"
    assert worker.api.outcomes == ["video_unreadable"]
    assert worker.stored == set()
    assert worker.runs == 0


@needs_ffmpeg
def test_a_try_after_a_failed_analysis_goes_on_from_the_rendition(worker):
    worker.fail_runs = 1

    assert worker.push(attempt=1) == 500
    assert worker.stored == {RENDITION}
    rendition = worker.media.clips.objects[RENDITION]

    assert worker.push(attempt=2) == 204
    assert worker.api.status == "completed"
    assert worker.media.clips.objects[RENDITION] is rendition


@needs_ffmpeg
def test_a_try_after_the_api_was_down_does_not_analyse_again(worker):
    worker.api.fail_next = ["analysed"]

    assert worker.push(attempt=1) == 500
    assert worker.push(attempt=2) == 204

    assert (worker.runs, len(worker.api.outcomes)) == (1, 1)


@needs_ffmpeg
def test_the_last_try_that_goes_wrong_fails_the_job_and_still_reaches_the_dead_letters(worker):
    worker.fail_runs = 5

    assert [worker.push(attempt=n) for n in range(1, 5)] == [500] * 4
    assert worker.api.status == "processing"

    assert worker.push(attempt=5) == 500
    assert worker.api.outcomes == ["processing_error"]
    assert worker.stored == {RENDITION}  # it may be the user's only copy


@needs_ffmpeg
def test_a_video_over_the_limit_is_refused_before_it_is_transcoded(worker):
    worker.api.max_clip_length_s = 1

    assert worker.push() == 204

    assert worker.api.status == "failed"
    assert (worker.stored, worker.runs) == (set(), 0)


def test_an_upload_for_a_job_that_already_failed_is_deleted(worker):
    worker.api.status = "failed"

    assert worker.push() == 204

    assert (worker.stored, worker.api.calls) == (set(), ["arrived"])


def test_a_failed_job_keeps_its_rendition_and_nothing_else(worker):
    worker.api.status = "failed"
    worker.media.clips.objects[RENDITION] = b"a video"
    worker.media.output.objects[RAW_OUTPUT] = b"{}"

    assert worker.push() == 204

    assert worker.stored == {RENDITION}


@needs_ffmpeg
def test_a_job_deleted_while_its_video_was_worked_on_leaves_nothing(worker):
    def delete_the_job():
        worker.api.status = None

    worker.before_analysis = delete_the_job

    assert worker.push() == 204

    assert worker.stored == set()


@needs_ffmpeg
def test_the_last_message_does_not_fail_the_video_that_is_being_worked_on(worker):
    answers = []
    worker.runner.wait_s = 0.05
    worker.before_analysis = lambda: answers.append(service.handle_upload(worker.runner, ORIGINAL, 5))

    assert worker.push(attempt=4) == 204

    assert answers == [503]
    assert worker.api.status == "completed"


def test_the_last_message_that_never_got_its_turn_fails_its_job(worker):
    worker.runner.wait_s = 0.05
    with worker.runner._one_at_a_time:
        assert worker.push(attempt=5) == 503
    assert worker.api.outcomes == ["processing_error"]


@needs_ffmpeg
def test_a_video_that_takes_too_long_to_transcode_is_tried_once(worker, monkeypatch):
    def slow(*args, **kwargs):
        raise subprocess.TimeoutExpired("ffmpeg", 300)

    monkeypatch.setattr(jobs, "transcode", slow)

    assert worker.push(attempt=1) == 204

    assert worker.api.outcomes == ["processing_error"]
    assert worker.stored == set()


@needs_ffmpeg
def test_an_answer_that_leaves_the_job_open_brings_the_message_back(worker, monkeypatch):
    monkeypatch.setattr(worker.api, "analysed", lambda *args: worker.api._instruction())
    assert worker.push() == 500


def test_an_object_of_no_known_job_is_left_to_the_buckets_own_rule(worker):
    worker.api.status = None

    assert worker.push() == 204

    assert worker.stored == {ORIGINAL}


def test_a_job_whose_files_are_gone_fails_and_can_be_sent_again(worker):
    del worker.media.uploads.objects[ORIGINAL]

    assert worker.push() == 204

    assert worker.api.outcomes == ["processing_error"]


def test_nothing_is_deleted_or_accepted_when_the_api_cannot_be_asked(worker):
    worker.api.fail_next = ["arrived"]

    assert worker.push() == 500

    assert worker.stored == {ORIGINAL}


def test_a_message_that_waits_too_long_for_another_video_is_sent_back(worker):
    worker.runner.wait_s = 0.05
    with worker.runner._one_at_a_time:
        assert worker.push(attempt=1) == 503

    assert worker.api.status == "queued"  # so that the job doesn't expire while it waits
    assert worker.stored == {ORIGINAL}


@pytest.mark.parametrize(
    "body",
    [
        "not json",
        "[]",
        "{}",
        '{"message": {}}',
        '{"message": {"data": "%%%"}}',
        '{"message": {"data": "e30="}}',  # {}
        '{"message": {"data": "W10="}}',  # []
        '{"message": {"data": "eyJuYW1lIjogN30="}}',  # {"name": 7}
    ],
)
def test_a_message_that_names_no_object_is_refused(worker, body):
    with worker.client as client:
        assert client.post("/pubsub/uploads", content=body).status_code == 400
    assert worker.api.calls == []


def test_without_its_settings_the_service_starts_and_sends_messages_back(monkeypatch):
    for name in ("VISION_API_URL", "VISION_UPLOADS_BUCKET", "VISION_CLIPS_BUCKET", "VISION_OUTPUT_BUCKET"):
        monkeypatch.delenv(name, raising=False)
    with TestClient(service.create_app(load_pose_model=lambda: "pose@test")) as client:
        assert client.get("/health").status_code == 200
        assert client.post("/pubsub/uploads", json=envelope()).status_code == 503
