"""The media buckets, as the worker uses them (infra/modules/pipeline)."""

from google.api_core import exceptions

# Per request, not per file: a file goes over in many.
TIMEOUT_S = 60


class Bucket:
    """One Cloud Storage bucket. An object, once there, is never replaced."""

    def __init__(self, client, name):
        self._bucket = client.bucket(name)

    def download(self, name, path):
        """Writes the object to `path`; False when there is none."""
        try:
            self._bucket.blob(name).download_to_filename(str(path), timeout=TIMEOUT_S)
        except exceptions.NotFound:
            return False
        return True

    def read(self, name):
        """The object's bytes; None when there is none."""
        try:
            return self._bucket.blob(name).download_as_bytes(timeout=TIMEOUT_S)
        except exceptions.NotFound:
            return None

    def create(self, name, path, content_type):
        """Stores the file at `path`; False, leaving what is there, when the object exists already."""
        try:
            self._bucket.blob(name).upload_from_filename(
                str(path), content_type=content_type, if_generation_match=0, timeout=TIMEOUT_S
            )
        except exceptions.PreconditionFailed:
            return False
        return True

    def delete(self, name):
        """Deletes the object if it is there."""
        try:
            self._bucket.blob(name).delete(timeout=TIMEOUT_S)
        except exceptions.NotFound:
            pass
