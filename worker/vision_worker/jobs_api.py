"""The worker's calls to the API (contracts/internal/worker-api/v1.json).

Each returns the API's instruction. Anything but a 200 raises, so that the message is tried again.
"""

import json

# The outcome call runs the analysis of the whole clip in the API.
TIMEOUT_S = 60


def google_session(audience):
    """HTTP calls signed with this service's own Google ID token, made for `audience`."""
    from google.auth.transport.requests import AuthorizedSession, Request
    from google.oauth2.id_token import fetch_id_token_credentials

    return AuthorizedSession(fetch_id_token_credentials(audience, request=Request()))


class JobsApi:
    def __init__(self, url, session):
        self._url = url.rstrip("/")
        self._session = session

    def arrived(self, object_name):
        return self._post("arrived", {"object": object_name})

    def processing(self, object_name, video):
        return self._post("processing", {"object": object_name, "video": video})

    def analysed(self, object_name, raw_output):
        """`raw_output` is the document as the JSON bytes that are stored, sent as they are."""
        name = json.dumps(object_name).encode()
        return self._send("outcome", b'{"object":' + name + b',"rawOutput":' + raw_output + b"}")

    def failed(self, object_name, reason):
        return self._post("outcome", {"object": object_name, "failure": reason})

    def _post(self, call, body):
        return self._send(call, json.dumps(body).encode())

    def _send(self, call, body):
        response = self._session.post(
            f"{self._url}/internal/worker/{call}",
            data=body,
            headers={"Content-Type": "application/json"},
            timeout=TIMEOUT_S,
            allow_redirects=False,
        )
        if response.status_code != 200:
            raise RuntimeError(f"the API answered {response.status_code} to {call}")
        return response.json()
