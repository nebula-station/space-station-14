from __future__ import annotations

import re
from functools import cache
from pathlib import Path

from .stems import stem

SLANG_FILE = Path(__file__).resolve().parent.parent / "knowledge" / "slang.ru.txt"
_WORD = re.compile(r"[^\W_]{2,}")


@cache
def slang() -> dict[str, str]:
    out = {}
    for line in SLANG_FILE.read_text(encoding="utf-8").splitlines():
        short, sep, full = line.partition("=")
        if sep and short.strip() and full.strip():
            out[short.strip().lower()] = full.strip().lower()
    return out


def abbreviations(text: str) -> set[str]:
    return {w for w in (m.lower() for m in _WORD.findall(text)) if w in slang()}


def expand(text: str) -> str:
    found = [slang()[w] for w in (m.lower() for m in _WORD.findall(text)) if w in slang()]
    return " ".join([text, *dict.fromkeys(found)])


def stems_of(text: str) -> set[str]:
    return {stem(w.lower()) for w in _WORD.findall(text)}
