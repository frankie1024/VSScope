from typing import Any, TypeVar

_ClipT = TypeVar("_ClipT")

__version__: str
__all__: list[str]

def is_preview() -> bool: ...
def set_output(
    clip: _ClipT,
    name: str | None = None,
    index: int | None = None,
    alpha: Any | None = None,
) -> _ClipT: ...
