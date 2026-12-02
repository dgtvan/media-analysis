"""Exceptions shared across the app."""


class MediaAnalysisError(Exception):
    """A failure the user can act on; the message is shown as-is."""

    exit_code = 1


class TemporaryError(MediaAnalysisError):
    """A failure that passes by itself: a service that can't be reached or refuses right now. Nothing for the user
    to do, so callers may analyse again later instead of reporting it as a problem."""
