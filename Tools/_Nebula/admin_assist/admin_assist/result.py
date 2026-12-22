from __future__ import annotations

from dataclasses import asdict, dataclass, field
from typing import Any

from .router import BUG, CHATTER, COMPLAINT, EMPTY, MECHANICS, REQUEST, ROUND_INFO, RULES, URGENT

UNRELIABLE = "ненадёжно"
LOGS_MARK, CLAIMS_MARK = "logs", "claims"

KIND_RU = {
    MECHANICS: "вопрос · механика",
    RULES: "вопрос · правила",
    ROUND_INFO: "вопрос · раунд",
    BUG: "баг",
    REQUEST: "просьба",
    COMPLAINT: "жалоба",
    URGENT: "срочно",
    CHATTER: "болтовня",
    EMPTY: "проблема не описана",
}


@dataclass(frozen=True)
class Line:
    label: str
    text: str
    mark: str | None = None


@dataclass(frozen=True)
class Source:
    id: str
    title: str
    detail: str = ""


@dataclass(frozen=True)
class Step:
    text: str
    link: str | None = None
    value: str = ""
    players: tuple[str, ...] = ()
    since: str | None = None
    until: str | None = None


@dataclass(frozen=True)
class Briefing:
    kind: str
    gist: str
    lines: tuple[Line, ...] = ()
    type: str | None = None
    priority: str | None = None
    confidence: str | None = None
    draft: str | None = None
    draft_no: str | None = None
    no_draft: str | None = None
    sources: tuple[Source, ...] = ()
    action: dict[str, str] | None = None
    unreliable: bool = False
    problems: tuple[str, ...] = ()
    citations: dict[str, tuple[int, ...]] = field(default_factory=dict)
    steps: tuple[Step, ...] = ()
    note: str | None = None
    attempts: int = 1
    model: str = ""
    cost_rub: float = 0.0
    prompts: tuple[list[dict[str, str]], ...] = ()

    @property
    def text(self) -> str:
        head = []
        if self.priority:
            head.append(f"Приоритет: {self.priority}")
        head.append(f"Тип: {self.type or KIND_RU.get(self.kind, self.kind)}")
        if self.gist:
            head.append(f"Суть: {self.gist}")
        head += [f"{line.label}: {line.text}" for line in self.lines]
        if self.draft:
            head.append(f"Черновик: {self.draft}")
        if self.draft_no:
            head.append(f"Черновик отказа: {self.draft_no}")
        return "\n".join(head)

    def fields(self) -> dict[str, Any]:
        return {
            "kind": self.kind,
            "title": KIND_RU.get(self.kind, self.kind),
            "gist": self.gist,
            "lines": [{"label": l.label, "text": l.text, "mark": l.mark} for l in self.lines],
            "confidence": self.confidence,
            "draft": self.draft,
            "draft_no": self.draft_no,
            "no_draft": self.no_draft,
            "sources": [{"id": s.id, "title": s.title, "detail": s.detail} for s in self.sources],
            "steps": [asdict(s) for s in self.steps],
            "action": self.action,
            "note": self.note,
        }
