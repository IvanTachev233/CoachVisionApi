"""The rendition: vision_worker.transcode, on small videos made here."""

import subprocess
from dataclasses import replace

import numpy as np
import pytest
from conftest import render_scene, write_clip
from media import ffmpeg, ffprobe, frame_times, needs_ffmpeg

from vision_worker.transcode import VideoUnreadable, probe, transcode

pytestmark = needs_ffmpeg

SOURCE = ("-f", "lavfi", "-i")


def make(path, size="320x240", rate=30, seconds=1, extra=()):
    ffmpeg(*SOURCE, f"testsrc2=size={size}:rate={rate}:duration={seconds}", "-pix_fmt", "yuv420p", *extra, path)
    return path


def rendition(source, limit_s=60):
    target = source.with_name("playback.mp4")
    transcode(source, target, probe(source), limit_s)
    return target


def video_stream(path):
    return next(s for s in ffprobe(path)["streams"] if s["codec_type"] == "video")


def test_probe_reads_length_rate_and_size(tmp_path):
    found = probe(make(tmp_path / "a.mp4", seconds=2))
    assert found.as_json() == {"durationS": pytest.approx(2.0), "frameRate": 30.0, "width": 320, "height": 240}


def test_a_sideways_video_comes_out_upright_with_no_rotation_left(tmp_path):
    ffmpeg("-display_rotation", "90", "-i", make(tmp_path / "flat.mp4"), "-c", "copy", tmp_path / "phone.mov")
    found = probe(tmp_path / "phone.mov")
    assert (found.width, found.height) == (240, 320)

    stream = video_stream(rendition(tmp_path / "phone.mov"))

    assert (stream["width"], stream["height"]) == (240, 320)
    assert not any("rotation" in side for side in stream.get("side_data_list", []))


def test_a_large_video_is_brought_down_to_1080_on_its_short_side(tmp_path):
    stream = video_stream(rendition(make(tmp_path / "a.mp4", size="2160x3840", rate=5)))
    assert (stream["width"], stream["height"]) == (1080, 1920)


def test_a_small_video_keeps_its_size_made_even(tmp_path):
    source = make(tmp_path / "a.mp4", size="321x241", extra=("-pix_fmt", "yuv444p"))
    stream = video_stream(rendition(source))
    assert (stream["width"], stream["height"], stream["pix_fmt"]) == (320, 240, "yuv420p")


def test_the_frames_and_their_times_are_kept_also_when_uneven(tmp_path):
    source = make(
        tmp_path / "a.mp4",
        rate=60,
        extra=("-vf", "select='not(eq(mod(n,7),3))'", "-fps_mode", "vfr", "-video_track_timescale", "90000"),
    )
    expected = frame_times(source)
    assert len(np.unique(np.diff(expected).round(4))) > 1  # uneven indeed

    np.testing.assert_allclose(frame_times(rendition(source)), expected, atol=0.001)


def test_slow_motion_is_brought_down_to_60_frames_a_second(tmp_path):
    times = frame_times(rendition(make(tmp_path / "a.mp4", rate=240)))
    assert len(times) == pytest.approx(60, abs=1)
    assert times[-1] == pytest.approx(1.0, abs=0.03)


def test_more_frames_than_the_file_declares_are_refused_not_analysed(tmp_path):
    # The index can be made to say anything; only the pictures themselves tell how many there are.
    source = make(tmp_path / "a.mp4", rate=240, seconds=2)
    declared = replace(probe(source), frame_rate=30.0)
    with pytest.raises(VideoUnreadable, match="frames"):
        transcode(source, tmp_path / "playback.mp4", declared, 1)
    assert len(frame_times(tmp_path / "playback.mp4")) == 122  # it stopped there, well before the end


@pytest.mark.parametrize("sound", ["flac", "pcm_mulaw", "pcm_alaw"])
def test_sound_that_phones_do_not_record_is_no_reason_to_refuse(tmp_path, sound):
    source = tmp_path / "a.mov" if sound != "flac" else tmp_path / "a.mp4"
    picture = (*SOURCE, "testsrc2=size=320x240:duration=1")
    ffmpeg(*picture, *SOURCE, "sine=duration=1", "-pix_fmt", "yuv420p", "-c:a", sound, source)
    assert video_stream(rendition(source))["codec_name"] == "h264"


def test_captions_are_no_reason_to_refuse(tmp_path):
    (tmp_path / "a.srt").write_text("1\n00:00:00,000 --> 00:00:01,000\nheavy\n")
    source = tmp_path / "a.mp4"
    ffmpeg("-i", make(tmp_path / "plain.mp4"), "-i", tmp_path / "a.srt", "-c:v", "copy", "-c:s", "mov_text", source)
    assert [s["codec_type"] for s in ffprobe(rendition(source))["streams"]] == ["video"]


def test_a_video_of_a_kind_no_phone_records_is_not_decoded(tmp_path):
    source = tmp_path / "a.mov"
    ffmpeg(*SOURCE, "testsrc2=size=320x240:duration=1", "-c:v", "qtrle", source)
    with pytest.raises(VideoUnreadable):
        rendition(source)


def test_the_sound_stays_and_the_place_and_device_go(tmp_path):
    source = tmp_path / "a.mov"
    ffmpeg(
        *SOURCE, "testsrc2=size=320x240:rate=30:duration=1", *SOURCE, "sine=duration=1",
        "-metadata", "com.apple.quicktime.location.ISO6709=+42.69+023.32/", "-metadata", "title=Secret gym",
        "-metadata:s:v:0", "handler_name=Ivan's phone", "-movflags", "use_metadata_tags", "-pix_fmt", "yuv420p", source,
    )  # fmt: skip
    assert b"ISO6709" in source.read_bytes()

    target = rendition(source)

    assert sorted(s["codec_name"] for s in ffprobe(target)["streams"]) == ["aac", "h264"]
    content = target.read_bytes()
    assert not any(word in content for word in (b"ISO6709", b"+42.69", b"Secret gym", b"Ivan's phone"))


def test_sound_that_cannot_be_decoded_is_left_out(tmp_path):
    source = tmp_path / "a.mp4"
    ffmpeg(
        *SOURCE, "testsrc2=size=320x240:rate=30:duration=1", *SOURCE, "sine=duration=1", "-pix_fmt", "yuv420p", source
    )
    content = source.read_bytes()
    assert content.count(b"mp4a") == 1
    source.write_bytes(content.replace(b"mp4a", b"zzzz").replace(b"esds", b"zzzz"))
    assert [s["codec_name"] for s in ffprobe(rendition(source))["streams"]] == ["h264"]


def test_playback_can_start_before_the_whole_file_is_there(tmp_path):
    content = rendition(make(tmp_path / "a.mp4")).read_bytes()
    assert content.index(b"moov") < content.index(b"mdat")


def test_no_more_than_the_limit_is_kept_whatever_the_file_says_of_its_length(tmp_path):
    assert frame_times(rendition(make(tmp_path / "a.mp4", seconds=4), limit_s=2))[-1] < 3.1


def test_opencvs_own_clips_are_read_too(tmp_path):
    source = write_clip(tmp_path / "a.mp4", [render_scene(320, 480) for _ in range(10)])
    assert len(frame_times(rendition(source))) == 10


def test_a_file_cut_short_before_its_index_is_unreadable(tmp_path):
    whole = make(tmp_path / "a.mp4").read_bytes()
    (tmp_path / "cut.mp4").write_bytes(whole[: len(whole) // 2])
    with pytest.raises(VideoUnreadable):
        probe(tmp_path / "cut.mp4")


def test_a_file_with_an_index_and_no_picture_that_decodes_is_unreadable(tmp_path):
    source = make(tmp_path / "a.mp4", extra=("-movflags", "+faststart"))
    content = source.read_bytes()
    start = content.index(b"mdat") + 4
    source.write_bytes(content[:start] + b"\x00" * (len(content) - start))
    with pytest.raises(VideoUnreadable):
        rendition(source)


def test_sound_alone_is_unreadable(tmp_path):
    ffmpeg(*SOURCE, "sine=duration=1", tmp_path / "a.m4a")
    with pytest.raises(VideoUnreadable):
        probe(tmp_path / "a.m4a")


def test_a_picture_too_large_for_the_machine_is_unreadable(tmp_path):
    with pytest.raises(VideoUnreadable):
        probe(make(tmp_path / "a.mp4", size="4400x1000", rate=5))


def test_a_playlist_that_names_other_files_is_not_followed(tmp_path):
    make(tmp_path / "other.ts")
    (tmp_path / "original").write_text("#EXTM3U\n#EXTINF:1,\nother.ts\n#EXT-X-ENDLIST\n")
    with pytest.raises(VideoUnreadable):
        probe(tmp_path / "original")


def test_a_run_that_takes_too_long_is_not_called_an_unreadable_file(tmp_path):
    source = make(tmp_path / "a.mp4")
    with pytest.raises(subprocess.TimeoutExpired):
        transcode(source, tmp_path / "b.mp4", probe(source), 60, timeout_s=0.001)
