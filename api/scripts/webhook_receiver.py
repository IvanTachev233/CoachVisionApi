#!/usr/bin/env python3
"""Receives Vision's webhooks and shows whether each is signed as the contract says (V2b).

    WEBHOOK_SECRET=<whsec_...> PORT=8080 python3 api/scripts/webhook_receiver.py [--fail-first N]

Prints each event's id, its type and "valid" or "invalid", and answers 204 or 401. With
--fail-first N the first N valid requests are answered 500, to see Vision try again: the same event
id comes back after about 5 minutes. During a rotation, WEBHOOK_SECRET may be either secret. Needs
an https address in front of it, since Vision sends to no other. Standard library only; never
prints the secret or a signature.
"""

import argparse
import hashlib
import hmac
import json
import os
import re
import sys
import time
from http.server import BaseHTTPRequestHandler, HTTPServer

MAX_AGE_S = 5 * 60
MAX_BODY = 64 * 1024
failures_left = 0


def is_valid(header, body, secret, now):
    """The contract's check: any v1= may match, compared in constant time, and t is recent."""
    match = re.fullmatch(r"t=([0-9]{1,12})((?:,v1=[0-9a-f]{64})+)", header or "")
    if not match or abs(now - int(match[1])) > MAX_AGE_S:
        return False
    # The key is the whole secret, whsec_ included.
    expected = hmac.new(secret.encode(), match[1].encode() + b"." + body, hashlib.sha256).hexdigest()
    return any([hmac.compare_digest(expected, given) for given in match[2].split(",v1=")[1:]])


class Receiver(BaseHTTPRequestHandler):
    def do_POST(self):
        global failures_left
        length = self.headers.get("Content-Length", "")
        if not length.isdigit() or int(length) > MAX_BODY:
            self.answer(400)
            return
        body = self.rfile.read(int(length))
        if is_valid(self.headers.get("Vision-Signature"), body, os.environ["WEBHOOK_SECRET"], time.time()):
            status = 500 if failures_left > 0 else 204
            failures_left = max(0, failures_left - 1)
            event = json.loads(body)
            same_id = event["id"] == self.headers.get("Vision-Event-Id")
            print(f"{event['id']} {event['type']} valid, answered {status}{'' if same_id else ' (Vision-Event-Id differs)'}", flush=True)
        else:
            # Nothing in it can be trusted, so it is shown escaped and cut short.
            status = 401
            print(f"{self.headers.get('Vision-Event-Id', 'no id')[:40]!r} invalid, answered 401", flush=True)
        self.answer(status)

    def answer(self, status):
        self.send_response(status)
        self.send_header("Content-Length", "0")
        self.end_headers()

    def log_message(self, *_):
        pass  # The lines above say it all; the default also prints the path.


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="Receives Vision's webhooks and checks their signatures.")
    parser.add_argument("--fail-first", type=int, default=0, metavar="N", help="answer the first N valid requests with 500")
    failures_left = parser.parse_args().fail_first
    if not os.environ.get("WEBHOOK_SECRET"):
        sys.exit("Set WEBHOOK_SECRET to the secret set-webhook printed.")
    port = int(os.environ.get("PORT", "8080"))
    print(f"Listening on port {port}.", flush=True)
    HTTPServer(("", port), Receiver).serve_forever()
