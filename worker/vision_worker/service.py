"""The worker as a web service, the way Cloud Run runs it.

    python -m vision_worker.service

At start it loads the pinned Full pose model (VS3's choice), and /health answers once that has
worked. Cloud Run's startup probe calls /health, so a revision whose model is missing, changed or
can't load never gets traffic. POST /pubsub/uploads takes the upload queue's messages, one per
uploaded video (infra/modules/pipeline). Cloud Run itself lets in only the queue's identity. Listens
on PORT (Cloud Run sets it; default 8080).

Settings (infra/deploy.sh): VISION_API_URL, VISION_UPLOADS_BUCKET, VISION_CLIPS_BUCKET and
VISION_OUTPUT_BUCKET, and VISION_PLATE_FINDER, how the plate is found: `shoulders` (default) or
`proposals`, which needs the plate proposer's model file: from the models folder, or else from the
private bucket VISION_MODELS_BUCKET. The image has no such file: the proposer ships only once its
training data's terms have been read (VS3 change 7).
"""

import base64
import binascii
import json
import logging
import os
import tempfile
import time
from contextlib import asynccontextmanager
from pathlib import Path

import uvicorn
from fastapi import FastAPI, Request, Response
from fastapi.concurrency import run_in_threadpool

from vision_worker import logs, models
from vision_worker.jobs import Busy, JobRunner, Media
from vision_worker.jobs_api import JobsApi, google_session
from vision_worker.pipeline import analyse
from vision_worker.pose import PoseLandmarkerEstimator, pose_model_name
from vision_worker.proposer import DFineProposer
from vision_worker.storage import Bucket
from vision_worker.video import VideoReader

POSE_MODEL = "full"

# How often the queue sends a message before it gives up on it (`max_delivery_attempts`).
MAX_ATTEMPTS = 5

logger = logging.getLogger(__name__)


def load_pose_model():
    """Checks the Full model file against its pin and loads it once; returns the model's name."""
    estimator = PoseLandmarkerEstimator(models.model_path(POSE_MODEL))
    estimator.close()
    return pose_model_name(POSE_MODEL)


def proposer_file(models_bucket):
    """The plate proposer's file, checked against its pin; fetched first when it isn't in the models folder."""
    if models.proposer_is_available() or models_bucket is None:
        return models.proposer_path()
    folder = Path(tempfile.mkdtemp(prefix="vision-models-"))
    if not models_bucket.download(models.PROPOSER_FILE, folder / models.PROPOSER_FILE):
        raise models.ModelError(f"{models.PROPOSER_FILE} is not in the models bucket")
    return models.proposer_path(folder)


def clip_analyser(finder, models_bucket=None):
    """The analysis of one rendition; stops the start-up if a model it needs isn't there."""
    if finder not in ("shoulders", "proposals"):
        raise ValueError(f"VISION_PLATE_FINDER is {finder!r}; it must be shoulders or proposals")
    pose_file = models.model_path(POSE_MODEL)
    plate_file = proposer_file(models_bucket) if finder == "proposals" else None

    def analyse_clip(path, job):
        estimator = PoseLandmarkerEstimator(pose_file)
        proposer = DFineProposer(plate_file) if plate_file else None
        try:
            with VideoReader(path) as reader:
                return analyse(
                    reader,
                    estimator,
                    job_id=job["id"],
                    pose_model=pose_model_name(POSE_MODEL),
                    proposer=proposer,
                    lift=job["lift"],
                )
        finally:
            estimator.close()
            if proposer is not None:
                proposer.close()

    return analyse_clip


def make_runner():
    """The runner the settings describe; None, and /health still answers, when they aren't there."""
    names = ("VISION_API_URL", "VISION_UPLOADS_BUCKET", "VISION_CLIPS_BUCKET", "VISION_OUTPUT_BUCKET")
    missing = [name for name in names if not os.environ.get(name)]
    if missing:
        logger.warning("no videos are accepted: settings are missing", extra={"fields": {"missing": missing}})
        return None
    from google.cloud import storage

    api_url, uploads, clips, output = (os.environ[name] for name in names)
    client = storage.Client()
    models_bucket = os.environ.get("VISION_MODELS_BUCKET")
    analyse_clip = clip_analyser(
        os.environ.get("VISION_PLATE_FINDER") or "shoulders", Bucket(client, models_bucket) if models_bucket else None
    )
    return JobRunner(
        JobsApi(api_url, google_session(api_url)),
        Media(uploads=Bucket(client, uploads), clips=Bucket(client, clips), output=Bucket(client, output)),
        analyse_clip,
    )


def read_message(body):
    """The object's name and the attempt's number (None if not said) from a push; ValueError if it has none."""
    try:
        envelope = json.loads(body)
        notice = json.loads(base64.b64decode(envelope["message"]["data"], validate=True))
        name, attempt = notice["name"], envelope.get("deliveryAttempt")
    except (KeyError, TypeError, AttributeError, binascii.Error, UnicodeDecodeError, json.JSONDecodeError) as error:
        raise ValueError("not a message about an object") from error
    if not isinstance(name, str) or not name:
        raise ValueError("the message names no object")
    return name, attempt if isinstance(attempt, int) else None


def handle_upload(runner, object_name, attempt):
    """The answer to one message: 204 ends it, anything else brings it back."""
    fields = {"object": object_name, "attempt": attempt}
    logger.info("message received", extra={"fields": fields})
    try:
        runner.handle(object_name)
        return 204
    except Busy as busy:
        logger.warning("still busy", extra={"fields": {**fields, "sameVideo": busy.same_video}})
        if busy.same_video:
            return 503  # failing the job here would spoil that work; if it fails too, the API ends the job after hours
        status = 503
    except Exception:
        logger.exception("the video wasn't processed", extra={"fields": fields})
        status = 500
    if attempt is not None and attempt >= MAX_ATTEMPTS:
        try:
            runner.give_up(object_name)
        except Exception:
            # The API fails a job by itself when nothing has happened to it for hours.
            logger.exception("the job couldn't be failed", extra={"fields": fields})
    return status  # after the last attempt too, so that the message is kept as a dead letter and alerts


def create_app(load_pose_model=load_pose_model, make_runner=make_runner):
    @asynccontextmanager
    async def lifespan(app):
        started = time.perf_counter()
        app.state.pose_model = load_pose_model()
        logger.info(
            "pose model loaded",
            extra={"fields": {"poseModel": app.state.pose_model, "seconds": round(time.perf_counter() - started, 2)}},
        )
        app.state.runner = make_runner()
        yield

    # A private service: no interactive docs or schema.
    app = FastAPI(lifespan=lifespan, docs_url=None, redoc_url=None, openapi_url=None)

    @app.get("/health")
    async def health():
        return {"status": "ok", "poseModel": app.state.pose_model}

    @app.post("/pubsub/uploads")
    async def upload_arrived(request: Request):
        try:
            object_name, attempt = read_message(await request.body())
        except ValueError as error:
            logger.error("message refused", extra={"fields": {"why": str(error)}})
            return Response(status_code=400)
        if app.state.runner is None:
            return Response(status_code=503)
        # In a thread: it takes minutes, and /health has to go on answering.
        return Response(status_code=await run_in_threadpool(handle_upload, app.state.runner, object_name, attempt))

    return app


def main():
    logs.configure()
    # uvicorn's own loggers go through the JSON handler; Cloud Run already logs each request.
    uvicorn.run(
        create_app(), host="0.0.0.0", port=int(os.environ.get("PORT", "8080")), log_config=None, access_log=False
    )


if __name__ == "__main__":
    main()
