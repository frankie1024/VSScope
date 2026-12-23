"""VSScope Python runtime helpers and CLI launcher package."""

from __future__ import annotations

import sys
from typing import Any

__version__ = "0.1.0"
__all__ = ["__version__", "is_preview", "set_output"]


def is_preview() -> bool:
    """Return True when the script is being evaluated inside VSScope / vsview / vspreview."""
    vsview = sys.modules.get("vsview")
    if vsview is not None and callable(getattr(vsview, "is_preview", None)):
        try:
            return bool(vsview.is_preview())
        except Exception:
            pass
    vspreview = sys.modules.get("vspreview")
    if vspreview is not None and callable(getattr(vspreview, "is_preview", None)):
        try:
            return bool(vspreview.is_preview())
        except Exception:
            pass
    return False


def set_output(
    clip: Any,
    name: str | None = None,
    index: int | None = None,
    alpha: Any | None = None,
) -> Any:
    """Register a VapourSynth clip output, preserving name and alpha inside VSScope."""
    vsview = sys.modules.get("vsview")
    if vsview is not None and callable(getattr(vsview, "set_output", None)):
        return vsview.set_output(clip, name=name, index=index, alpha=alpha)

    out_index = 0 if index is None else int(index)
    if alpha is not None:
        clip.set_output(out_index, alpha=alpha)
    else:
        clip.set_output(out_index)
    return clip
