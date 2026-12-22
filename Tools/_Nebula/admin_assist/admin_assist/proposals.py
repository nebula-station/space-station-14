from __future__ import annotations

import json
import logging
import re
from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from datetime import datetime, timedelta
from typing import Any

from .conversation import ANSWERED, CURRENT, STAFF, Conversation, Episode, _answered, full_episode, is_ack
from .jsonout import BadJson, list_of, read_object, text_of
from .knowledge import Card, Knowledge
from .knowledge.sources import FAQ, ISSUE
from .policy import cut_at_sentence, plain
from .render import load_prompt, safe
from .router import Chat

log = logging.getLogger(__name__)

FEATURE = "proposals"
NONE, TESTCASE = "none", "testcase"
NEW, QUEUED, SAVED, DROPPED = "new", "queued", "saved", "dropped"
MAX_KNOWN = 8
MAX_QUESTION, MAX_ANSWER, MAX_TAGS = 200, 600, 8
ENTRY = "entry"
_HEDGE = re.compile(r"\b(?:вроде|возможно|наверно(?:е)?|кажется|скорее всего|не уверен\w*)\b", re.I)


@dataclass(frozen=True)
class Proposal:
    kind: str
    question: str
    answer: str = ""
    tags: tuple[str, ...] = ()
    unsure: bool = False
    updates: int | None = None
    report: dict[str, str] | None = None


def entry_card(row: Mapping) -> Card:
    return Card(
        source=FAQ if row["kind"] == "faq" else ISSUE,
        key=f"{ENTRY}{row['entry_id']}",
        title=row["question"],
        text=row["answer"],
        path="база",
        fork=True,
        checked=row["checked"],
        tags=tuple(row["tags"]),
    )


def finished(conversation: Conversation, now: datetime, quiet: timedelta) -> list[Episode]:
    found = []
    for episode in conversation.episodes:
        if not any(m.source == STAFF for m in episode.messages) or episode.messages[0].source == STAFF:
            continue
        if episode.status == CURRENT:
            last = episode.messages[-1]
            thanked = last.source != STAFF and is_ack(last.text)
            if not _answered(episode.messages) or not (thanked or now - last.at >= quiet):
                continue
        elif episode.status != ANSWERED:
            continue
        found.append(episode)
    return found


def answered_by(episode: Episode):
    return next((m.sender for m in reversed(episode.messages) if m.source == STAFF), None)


def parse(text: str, known: Sequence[Card], episode: Episode) -> Proposal:
    raw = read_object(text)
    kind = text_of(raw.get("kind")).lower()
    question = cut_at_sentence(plain(text_of(raw.get("question"))), MAX_QUESTION)
    answer = cut_at_sentence(plain(text_of(raw.get("answer"))), MAX_ANSWER)
    if kind not in (FAQ, ISSUE) or not question or (kind == FAQ and not answer):
        return Proposal(NONE, "")
    said = " ".join(m.text for m in episode.messages if m.source == STAFF)
    update = text_of(raw.get("update"))
    entry = re.fullmatch(rf"{ENTRY}(\d+)", update)
    report = None
    if kind == ISSUE and isinstance(raw.get("report"), dict):
        report = {k: plain(text_of(raw["report"].get(k)))[:600] for k in ("title", "steps", "expected", "actual")}
        report = report if report["title"] else None
    return Proposal(
        kind=kind,
        question=question,
        answer=answer,
        tags=tuple(plain(t)[:40] for t in list_of(raw.get("tags"), MAX_TAGS)),
        unsure=raw.get("unsure") is True or bool(_HEDGE.search(said)),
        updates=int(entry.group(1)) if entry and update in {c.key for c in known if c.source == kind} else None,
        report=report,
    )


async def draft(llm: Chat, episode: Episode, kb: Knowledge | None, clock) -> Proposal:
    known: list[Card] = []
    if kb is not None:
        hits = kb.search(" ".join(m.text for m in episode.messages), kinds=(FAQ, ISSUE), limit=MAX_KNOWN)
        known = [h.card for h in hits]
    listed = "\n".join(f"{c.key}: {c.title} = {c.text}" for c in known) or "пусто"
    names = {m.name for m in episode.messages}
    user = f"Известные записи:\n{safe(listed, 4000, keep_newlines=True)}\n\nЭпизод:\n{full_episode(episode, clock, safe)}"
    messages = [{"role": "system", "content": load_prompt("proposals")}, {"role": "user", "content": user}]
    result = await llm.chat(FEATURE, messages, max_tokens=900)
    try:
        found = parse(result.text, known, episode)
    except BadJson as e:
        log.info("proposal not readable: %s", e)
        return Proposal(NONE, "")
    said = f"{found.question} {found.answer}".lower()
    if any(len(n) >= 4 and n.lower() in said for n in names):
        return Proposal(NONE, "")
    return found


def edited(row: Mapping, text: str | None) -> dict[str, Any]:
    out = {"question": row["question"], "answer": row["answer"]}
    if text:
        try:
            change = json.loads(text)
        except ValueError:
            change = None
        if isinstance(change, dict):
            for key, limit in (("question", MAX_QUESTION), ("answer", MAX_ANSWER)):
                if isinstance(change.get(key), str) and change[key].strip():
                    out[key] = plain(change[key].strip())[:limit]
    return out


def report_body(report: Mapping[str, str]) -> str:
    labels = (("steps", "Шаги"), ("expected", "Ожидалось"), ("actual", "Получилось"))
    return "\n".join(f"{label}: {report[key]}" for key, label in labels if report.get(key))
