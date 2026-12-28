#!/usr/bin/env python3
"""Shows that Cloud Storage enforces what the API's upload URLs promise (V3b).

    VISION_URL=<the staging API's address> VISION_KEY=<a test key> python3 api/scripts/check_uploads.py

The unit tests show what is signed; only the real bucket can show that anything else is refused.
Uploads random bytes, never a video, and prints no URL or key. Takes a little over 15 minutes,
nearly all of it waiting for a URL to expire; --skip-expiry leaves that check out. Standard
library only. Uses 4 of the tenant's concurrent jobs, and two hold their place for a day: use a
new tenant for a second run.
"""

import http.client
import json
import os
import sys
import time
import uuid
from datetime import datetime, timezone
from urllib.parse import urlsplit

MIB = 1024 * 1024
failures = 0


def call(method, url, headers=None, body=None):
    parts = urlsplit(url)
    connect = http.client.HTTPSConnection if parts.scheme == "https" else http.client.HTTPConnection
    connection = connect(parts.netloc, timeout=120)
    try:
        connection.request(method, f"{parts.path}?{parts.query}" if parts.query else parts.path, body, headers or {})
        response = connection.getresponse()
        return response.status, response.headers, response.read()
    finally:
        connection.close()


def check(what, ok, got):
    global failures
    failures += not ok
    print(f"{'ok  ' if ok else 'FAIL'}  {what}: {got}", flush=True)


def create(size, mode, key=None):
    body = {
        "lift": "squat",
        "features": ["velocity"],
        "subjectId": "sub_upload_check",
        "trainingAllowed": False,
        "video": {"contentType": "video/mp4", "sizeBytes": size, "uploadMode": mode},
    }
    headers = {"Authorization": f"Bearer {os.environ['VISION_KEY']}", "Content-Type": "application/json"}
    if key:
        headers["Idempotency-Key"] = key
    status, _, text = call("POST", os.environ["VISION_URL"].rstrip("/") + "/v1/jobs", headers, json.dumps(body))
    if status != 201:
        sys.exit(f"POST /v1/jobs answered {status}: {text.decode(errors='replace')[:300]}")
    return json.loads(text)


def cut_connection(url, data, sent):
    """Starts sending all of data and drops the connection after `sent` bytes."""
    parts = urlsplit(url)
    connect = http.client.HTTPSConnection if parts.scheme == "https" else http.client.HTTPConnection
    connection = connect(parts.netloc, timeout=120)
    connection.putrequest("PUT", f"{parts.path}?{parts.query}")
    connection.putheader("Content-Length", str(len(data)))
    connection.putheader("Content-Range", f"bytes 0-{len(data) - 1}/{len(data)}")
    connection.endheaders()
    connection.send(data[:sent])
    connection.close()


def single():
    data = os.urandom(MIB)
    upload = create(len(data), "single")["upload"]
    url, headers = upload["url"], upload["headers"]
    refused = range(400, 500)

    status, _, _ = call("PUT", url, {**headers, "Content-Type": "video/webm"}, data)
    check("another content type is refused", status in refused, status)
    status, _, _ = call("PUT", url, headers, data + b"x")
    check("one byte too many is refused", status in refused, status)
    status, _, _ = call("PUT", url, headers, data[:-1])
    check("one byte too few is refused", status in refused, status)
    status, _, _ = call("PUT", url, {"Content-Type": "video/mp4"}, data + b"x")
    check("leaving the size header out is refused", status in refused, status)
    status, _, _ = call("PUT", url, headers, data)
    check("the declared video is accepted", status == 200, status)
    status, _, _ = call("PUT", url, headers, data)
    check("the same URL can't replace it", status in refused, status)


def resumable():
    data = os.urandom(16 * MIB)
    key = str(uuid.uuid4())
    job = create(len(data), "resumable", key)
    url = job["upload"]["url"]
    cut_connection(url, data, 12 * MIB)
    time.sleep(3)

    again = create(len(data), "resumable", key)
    same = again["id"] == job["id"] and again["upload"]["url"] == url
    check("a repeated request returns the same job and session", same, "same" if same else "different")

    status, headers, _ = call("PUT", url, {"Content-Length": "0", "Content-Range": "bytes */*"})
    offset = int(headers["Range"].rsplit("-", 1)[1]) + 1 if headers.get("Range") else 0
    check("a cut upload keeps what arrived", status == 308 and offset > 0, f"{status}, {offset / MIB:.2f} of 16 MiB")
    rest = {"Content-Range": f"bytes {offset}-{len(data) - 1}/{len(data)}"}
    status, _, _ = call("PUT", url, rest, data[offset:])
    check("it finishes from there", status in (200, 201), status)

    url = create(MIB, "resumable")["upload"]["url"]
    status, _, _ = call("PUT", url, {"Content-Range": f"bytes 0-{MIB}/{MIB + 1}"}, os.urandom(MIB + 1))
    check("a session refuses a bigger video than declared", status in range(400, 500), status)


def expired(upload, data):
    expires_at = datetime.fromisoformat(upload["expiresAt"].replace("Z", "+00:00"))
    wait = (expires_at - datetime.now(timezone.utc)).total_seconds() + 5
    print(f"      waiting {wait / 60:.0f} minutes for a URL to expire ...", flush=True)
    time.sleep(max(wait, 0))
    status, _, _ = call("PUT", upload["url"], upload["headers"], data)
    check("an expired URL is refused", status in range(400, 500), status)


def main():
    for name in ("VISION_URL", "VISION_KEY"):
        if not os.environ.get(name):
            sys.exit(f"Set {name} first; see the top of this file.")
    data = os.urandom(MIB)
    # Made first, so that its 15 minutes run while the others are checked.
    expiring = None if "--skip-expiry" in sys.argv else create(len(data), "single")["upload"]
    single()
    resumable()
    if expiring:
        expired(expiring, data)
    print("All checks passed." if failures == 0 else f"{failures} checks failed.")
    sys.exit(failures > 0)


if __name__ == "__main__":
    main()
