"""Makes the rendition: the one compressed copy of an upload that is kept, played back and analysed.

ffprobe and ffmpeg are run as programs. The upload is a stranger's file, so both are held to reading
an MP4 or MOV from the one path given: a playlist, or a file that names other files or addresses, is
unreadable, whatever its name says.
"""

import json
import math
import subprocess
from dataclasses import dataclass

MAX_SHORT_SIDE = 1080
MAX_FRAME_RATE = 60.0
# Decoding holds many frames in memory; more than 4K doesn't fit the worker's. (draft, Ivan to confirm)
MAX_LONG_SIDE = 4096
# A 60-second clip has to be transcoded and analysed within the queue's 10 minutes.
TRANSCODE_TIMEOUT_S = 300
PROBE_TIMEOUT_S = 30

# What phones and cameras record in an MP4 or MOV, and what editing apps add; ffmpeg knows hundreds
# more, and each is code a stranger's file could reach. ffprobe refuses the whole file for one track
# that isn't listed, also one that would be left out.
_CODECS = (
    "h264,hevc,vp9,av1,libdav1d,mpeg4,h263,prores,mjpeg,"
    "aac,alac,mp3,mp3float,ac3,eac3,opus,libopus,amrnb,amrwb,"
    "pcm_s16le,pcm_s16be,pcm_s24le,pcm_s24be,pcm_s32le,pcm_f32le,pcm_mulaw,pcm_alaw,flac,"
    "mov_text,png"
)
_INPUT = ("-protocol_whitelist", "file", "-codec_whitelist", _CODECS, "-f", "mov")


class VideoUnreadable(Exception):
    """The file is not a video that can be decoded; trying again gives the same."""


@dataclass(frozen=True)
class Probe:
    """What a file says of itself. The size is upright: after its rotation."""

    duration_s: float
    frame_rate: float
    width: int
    height: int

    def as_json(self):
        """The contract's VideoInfo."""
        return {
            "durationS": self.duration_s,
            "frameRate": self.frame_rate,
            "width": self.width,
            "height": self.height,
        }


def _run(command, timeout_s):
    result = subprocess.run(command, check=False, capture_output=True, text=True, errors="replace", timeout=timeout_s)
    if result.returncode < 0:
        # Stopped from outside, by the memory limit for one: that says nothing about the file.
        raise RuntimeError(f"{command[0]} was stopped by signal {-result.returncode}")
    if result.returncode != 0:
        raise VideoUnreadable(f"{command[0]}: {result.stderr.strip()[-500:]}")
    return result.stdout


def _ratio(text):
    above, _, below = (text or "").partition("/")
    try:
        value = float(above) / float(below or 1)
    except (ValueError, ZeroDivisionError):
        return 0.0
    return value if math.isfinite(value) else 0.0


def probe(path):
    """Reads the file's index, not its pictures."""
    # `V` is a video that isn't a cover picture.
    output = _run(
        ["ffprobe", "-v", "error", *_INPUT, "-select_streams", "V:0", "-show_streams", "-show_format"]
        + ["-of", "json", str(path)],
        PROBE_TIMEOUT_S,
    )
    found = json.loads(output)
    if not found.get("streams"):
        raise VideoUnreadable("the file has no video")
    stream = found["streams"][0]
    width, height = int(stream.get("width", 0)), int(stream.get("height", 0))
    turned = next((side["rotation"] for side in stream.get("side_data_list", []) if "rotation" in side), 0)
    if round(turned / 90) % 2:
        width, height = height, width
    duration = _ratio(stream.get("duration")) or _ratio(found["format"].get("duration"))
    rate = _ratio(stream.get("avg_frame_rate")) or _ratio(stream.get("r_frame_rate"))
    if min(width, height) < 2 or duration <= 0 or rate <= 0:
        raise VideoUnreadable(f"the video has no size, length or frame rate ({width}x{height}, {duration} s, {rate})")
    if max(width, height) > MAX_LONG_SIDE:
        raise VideoUnreadable(f"the picture is too large ({width}x{height})")
    return Probe(duration, rate, width, height)


def rendition_size(width, height):
    """The upright size, its short side at most MAX_SHORT_SIDE, both sides even as H.264 needs them."""
    scale = min(1.0, MAX_SHORT_SIDE / min(width, height))
    return tuple(max(2, 2 * int(side * scale / 2 + 1e-6)) for side in (width, height))


def transcode(source, target, found, limit_s, timeout_s=TRANSCODE_TIMEOUT_S):
    """Writes `source` to `target` as an H.264 MP4 that plays anywhere and starts before it is all there.

    Every frame keeps its own time, except that a video of more than 60 frames a second is thinned to
    60. The sound is kept. Everything else is left out, above all the tags where a phone writes the
    place. A second past `limit_s` is the end, whatever length the file gave itself, and so is the
    number of frames that fit in it.
    """
    try:
        _transcode(source, target, found, limit_s, timeout_s, ["-map", "0:a:0?"])
    except VideoUnreadable:
        # The sound may be what can't be decoded; the picture is what counts.
        _transcode(source, target, found, limit_s, timeout_s, ["-an"])
    if _frame_count(target) >= _most_frames(limit_s):
        raise VideoUnreadable("the video holds more frames than its length and frame rate allow")


def _most_frames(limit_s):
    """More than any video within the limit has. The rate a file declares can't be relied on."""
    return int((limit_s + 1) * (MAX_FRAME_RATE + 1))


def _frame_count(path):
    """Only for a file made here: read from its index."""
    command = ["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=nb_frames"]
    return int(_run([*command, "-of", "default=nw=1:nk=1", str(path)], PROBE_TIMEOUT_S))


def _transcode(source, target, found, limit_s, timeout_s, sound):
    width, height = rendition_size(found.width, found.height)
    # ffmpeg turns the picture upright by itself, before these.
    filters = [f"scale={width}:{height}", "format=yuv420p"]
    if found.frame_rate > MAX_FRAME_RATE + 1:
        filters.insert(0, f"fps={MAX_FRAME_RATE:g}")
    _run(
        ["ffmpeg", "-nostdin", "-hide_banner", "-v", "error", "-y", *_INPUT, "-i", str(source)]
        + ["-map", "0:V:0", *sound, "-map_metadata", "-1", "-map_metadata:s", "-1", "-map_chapters", "-1"]
        + ["-t", str(limit_s + 1), "-frames:v", str(_most_frames(limit_s)), "-vf", ",".join(filters)]
        # The frames' own times, not a steady beat: phones record at an uneven rate.
        + ["-fps_mode", "vfr", "-enc_time_base:v", "filter", "-video_track_timescale", "90000"]
        + ["-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-profile:v", "high"]
        + ["-c:a", "aac", "-b:a", "96k", "-ac", "2"]
        + ["-movflags", "+faststart", "-f", "mp4", str(target)],
        timeout_s,
    )
    probe(target)  # ffmpeg can end well without having written a single picture
