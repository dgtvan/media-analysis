"""The error event the tray app reads when a run fails."""

from __future__ import annotations

import json

import pytest

from media_analysis.cli.app import _fail
from media_analysis.cli.sinks import JsonSink
from media_analysis.engine.errors import MediaAnalysisError, TemporaryError


@pytest.mark.parametrize("error, temporary", [
    (TemporaryError("Azure AI Speech could not be reached."), True),
    (MediaAnalysisError("No video or audio files found."), False),
])
def test_error_event_says_whether_the_failure_passes_by_itself(capsys, error, temporary):
    _fail(JsonSink(), error)
    event = json.loads(capsys.readouterr().out.strip())
    assert event["event"] == "error"
    assert event["message"] == str(error)
    assert event["temporary"] is temporary
