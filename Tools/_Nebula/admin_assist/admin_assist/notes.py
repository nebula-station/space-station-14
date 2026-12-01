from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path

from .knowledge.sources import KNOWLEDGE_DIR

MAX_NOTES = 4000
MAX_PLAYBOOK = 3000


@dataclass(frozen=True)
class Playbook:
    title: str
    text: str


def read_notes(directory: Path = KNOWLEDGE_DIR) -> str:
    path = directory / "assist_notes.md"
    return path.read_text(encoding="utf-8").strip()[:MAX_NOTES] if path.is_file() else ""


def read_playbooks(directory: Path = KNOWLEDGE_DIR) -> dict[str, Playbook]:
    found = {}
    for path in sorted((directory / "playbooks").glob("*.md")):
        title, _, body = path.read_text(encoding="utf-8").strip().partition("\n")
        title = title.lstrip("# ").strip()
        if title and body.strip():
            found[title.lower()] = Playbook(title, body.strip()[:MAX_PLAYBOOK])
    return found
