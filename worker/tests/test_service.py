"""The worker's web service on Cloud Run (vision_worker.service)."""

import hashlib

import pytest
from fastapi.testclient import TestClient
from media import FakeBucket

from vision_worker import models, service


def test_health_answers_once_the_pose_model_has_loaded():
    app = service.create_app(load_pose_model=lambda: "pose-model@test")
    with TestClient(app) as client:
        response = client.get("/health")
    assert response.status_code == 200
    assert response.json() == {"status": "ok", "poseModel": "pose-model@test"}


def test_startup_fails_when_the_pose_model_does_not_load():
    def broken():
        raise models.ModelError("model file not found")

    app = service.create_app(load_pose_model=broken)
    with pytest.raises(models.ModelError), TestClient(app):
        pass


def test_no_docs_or_unknown_routes_are_served():
    app = service.create_app(load_pose_model=lambda: "pose-model@test")
    with TestClient(app) as client:
        assert client.get("/docs").status_code == 404
        assert client.get("/openapi.json").status_code == 404
        assert client.get("/").status_code == 404


def test_the_service_runs_the_full_pose_model():
    assert service.POSE_MODEL == "full"


@pytest.mark.skipif(not models.is_available("full"), reason="Full pose model file not downloaded")
def test_the_real_full_model_loads(monkeypatch):
    monkeypatch.delenv("VISION_MODEL_DIR", raising=False)
    app = service.create_app()
    with TestClient(app) as client:
        body = client.get("/health").json()
    assert body["poseModel"].startswith("mediapipe-pose-landmarker-full@")


def test_the_deployed_finder_needs_no_plate_proposer(monkeypatch, tmp_path):
    monkeypatch.setattr(models, "model_path", lambda variant: tmp_path / "pose.task")
    monkeypatch.setattr(models, "proposer_path", lambda folder=None: pytest.fail("the proposer was asked for"))
    assert callable(service.clip_analyser("shoulders"))


@pytest.mark.parametrize("stored", [None, b"some other model"])
def test_the_service_does_not_start_with_a_missing_or_changed_proposer(monkeypatch, tmp_path, stored):
    monkeypatch.setenv("VISION_MODEL_DIR", str(tmp_path))
    bucket = FakeBucket()
    if stored is not None:
        bucket.objects[models.PROPOSER_FILE] = stored
    with pytest.raises(models.ModelError):
        service.proposer_file(bucket)
    with pytest.raises(models.ModelError):
        service.proposer_file(None)


def test_the_pinned_proposer_is_taken_from_the_models_bucket(monkeypatch, tmp_path):
    monkeypatch.setenv("VISION_MODEL_DIR", str(tmp_path))
    monkeypatch.setattr(models, "PROPOSER_SHA256", hashlib.sha256(b"the pinned model").hexdigest())
    bucket = FakeBucket()
    bucket.objects[models.PROPOSER_FILE] = b"the pinned model"
    assert service.proposer_file(bucket).read_bytes() == b"the pinned model"


def test_an_unknown_finder_stops_the_start():
    with pytest.raises(ValueError, match="VISION_PLATE_FINDER"):
        service.clip_analyser("guess")
