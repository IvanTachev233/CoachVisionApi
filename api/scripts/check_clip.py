#!/usr/bin/env python3
"""Sends one real clip through a deployed Vision and waits for its results (V3c).

    VISION_URL=<the staging API's address> VISION_KEY=<a test key> python3 api/scripts/check_clip.py CLIP.mp4

Creates a job for a squat, uploads the clip, and follows the job until it is over. A clip that
isn't a video shows the other end: the job has to end as `failed`, with a reason. Prints the job's
id, which names its files in the buckets, and what came back; no URL or key. Standard library
only.
"""

import json
import os
import sys
import time

from check_uploads import call

LONGEST_WAIT_S = 20 * 60


def main():
    if len(sys.argv) != 2:
        sys.exit("Name one clip; see the top of this file.")
    for name in ("VISION_URL", "VISION_KEY"):
        if not os.environ.get(name):
            sys.exit(f"Set {name} first; see the top of this file.")
    with open(sys.argv[1], "rb") as file:
        clip = file.read()
    jobs = os.environ["VISION_URL"].rstrip("/") + "/v1/jobs"
    headers = {"Authorization": f"Bearer {os.environ['VISION_KEY']}", "Content-Type": "application/json"}
    body = {
        "lift": "squat",
        "features": ["rep_count", "velocity", "bar_path", "verification_checks"],
        "subjectId": "sub_clip_check",
        "trainingAllowed": False,
        "video": {"contentType": "video/mp4", "sizeBytes": len(clip), "uploadMode": "single"},
    }
    status, _, text = call("POST", jobs, headers, json.dumps(body))
    if status != 201:
        sys.exit(f"POST /v1/jobs answered {status}: {text.decode(errors='replace')[:300]}")
    job = json.loads(text)
    print(f"job {job['id']}: {len(clip) / 1e6:.1f} MB", flush=True)
    status, _, _ = call("PUT", job["upload"]["url"], job["upload"]["headers"], clip)
    if status != 200:
        sys.exit(f"The upload answered {status}.")

    started, seen = time.monotonic(), None
    while job["status"] not in ("completed", "failed"):
        if time.monotonic() - started > LONGEST_WAIT_S:
            sys.exit("The job isn't over after 20 minutes.")
        time.sleep(5)
        status, _, text = call("GET", f"{jobs}/{job['id']}", headers)
        if status != 200:
            sys.exit(f"GET /v1/jobs answered {status}.")
        job = json.loads(text)
        if job["status"] != seen:
            seen = job["status"]
            print(f"{time.monotonic() - started:5.0f} s  {seen}", flush=True)

    if job["status"] == "failed":
        print("failure:", json.dumps(job["failure"]))
        return
    for feature, result in job["results"].items():
        result = result.get("squatDepth", result)
        about = {key: result[key] for key in ("outcome", "reason", "count", "confidence") if key in result}
        print(f"{feature}: {json.dumps(about)}")
    status, answer, video = call("GET", job["playback"]["url"])
    print(f"playback: {status}, {answer['Content-Type']}, {len(video) / 1e6:.1f} MB")


if __name__ == "__main__":
    main()
