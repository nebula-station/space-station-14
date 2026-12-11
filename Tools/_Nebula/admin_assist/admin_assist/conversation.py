from __future__ import annotations

import json
from collections.abc import Mapping, Sequence
from dataclasses import dataclass, replace
from datetime import datetime, timedelta
from uuid import UUID

from .slang import abbreviations
from .stems import stem, words

PLAYER, STAFF, STAFF_INTERNAL = "player", "staff", "staff_internal"
CURRENT, OPEN, ANSWERED = "current", "open", "answered"

EPISODE_GAP = timedelta(minutes=5)
ANSWERED_GAP = timedelta(minutes=3)
ACK_GAP = timedelta(seconds=60)
LINK_GAP = timedelta(minutes=3)
PREVIOUS_ROUND_TAIL = timedelta(minutes=30)
MAX_CHARS = 9000
MAX_TEXT = 600
LINE_CHARS = 80
OPEN_LEAD = 2
MIN_TERM = 5

_THANKS = frozenset("спасибо спс спасиб пасиб пасиба пасибо благодарю благодарствую thanks thx".split())
_WEAK_ACK = frozenset("понял поняла понятно пон ок окей окай ладно хорошо ясно найш угу ага принял принято круто".split())
_ACK_FILLER = frozenset("ну да всё все тогда так".split())
_ADDS = frozenset("ещё еще тоже опять снова".split())
_OPENERS = frozenset("а и кстати".split())
_PRONOUNS = frozenset("это этот эта эти этого этому этим он она оно они его её ее их ему ей им там туда оттуда тот та те".split())
_COMMON = frozenset(
    stem(w)
    for w in (
        "пожалуйста здравствуйте привет сейчас почему просто нужно сделать может можно можете могу когда только "
        "какой какая какие такой такая такое такие потом тогда больше меньше очень вообще короче админ админы "
        "игрок игроки раунд сервер станция станции делать говорит говорят сказал хочу хотел знаю знать давай дайте "
        "помогите помощь вопрос человек который которая которые чтобы будет было была были есть меня тебя себя "
        "которого почем что-то кто-то какой-то ничего никто нельзя надо работает работать человека играть играю"
    ).split()
)


@dataclass(frozen=True)
class Message:
    id: int
    at: datetime
    source: str
    sender: UUID
    name: str
    text: str
    round_id: int | None
    new: bool = False


@dataclass(frozen=True)
class PreviousBriefing:
    summary_id: int
    through_message_id: int
    text: str
    trace: tuple[str, ...] = ()


@dataclass(frozen=True)
class Episode:
    id: str
    messages: tuple[Message, ...]
    status: str
    link: str | None = None

    @property
    def full(self) -> bool:
        return self.status != ANSWERED or self.link is not None

    @property
    def shown(self) -> tuple[Message, ...]:
        if self.status != OPEN:
            return self.messages
        return self.messages[max(0, _first_waiting(self.messages) - OPEN_LEAD) :]


@dataclass(frozen=True)
class Conversation:
    owner: UUID
    round_id: int | None
    episodes: tuple[Episode, ...]
    previous: PreviousBriefing | None = None

    @property
    def messages(self) -> tuple[Message, ...]:
        return tuple(m for e in self.episodes for m in e.messages)

    @property
    def player_messages(self) -> tuple[Message, ...]:
        return tuple(m for m in self.messages if m.source == PLAYER)

    @property
    def current(self) -> Episode | None:
        return next((e for e in self.episodes if e.status == CURRENT), None)

    @property
    def focus(self) -> tuple[Message, ...]:
        return tuple(m for e in self.episodes if e.full for m in e.shown)

    @property
    def last_id(self) -> int:
        return max((m.id for m in self.messages), default=0)

    @property
    def last_at(self) -> datetime | None:
        return max((m.at for m in self.messages), default=None)

    @property
    def internal_texts(self) -> tuple[str, ...]:
        return tuple(m.text for m in self.messages if m.source == STAFF_INTERNAL)

    @property
    def staff_replied(self) -> bool:
        return any(m.source == STAFF and m.round_id == self.round_id for m in self.messages)

    def episode(self, episode_id: str) -> Episode | None:
        return next((e for e in self.episodes if e.id == episode_id), None)

    def link(self, ids: Sequence[str], reason: str = "роутер") -> Conversation:
        wanted = set(ids)
        episodes = tuple(
            replace(e, link=reason) if e.id in wanted and e.status == ANSWERED and e.link is None else e
            for e in self.episodes
        )
        return replace(self, episodes=episodes)


def message_of(row: Mapping, *, through: int | None = None) -> Message:
    if row["admin_only"]:
        source = STAFF_INTERNAL
    elif row["sender_is_admin"]:
        source = STAFF
    else:
        source = PLAYER
    return Message(
        id=row["ahelp_message_id"],
        at=row["sent_at"],
        source=source,
        sender=row["sender_user_id"],
        name=row["sender_name"],
        text=row["text"],
        round_id=row["round_id"],
        new=through is not None and row["ahelp_message_id"] > through,
    )


def is_ack(text: str) -> bool:
    if "?" in text:
        return False
    said = words(text)
    if not said:
        return False
    if any(w in _THANKS for w in said):
        return len(said) <= 12
    return len(said) <= 4 and any(w in _WEAK_ACK for w in said) and all(w in _WEAK_ACK or w in _ACK_FILLER for w in said)


def _answered(messages: Sequence[Message]) -> bool:
    replied = False
    waiting = False
    for m in messages:
        if m.source == STAFF:
            replied, waiting = True, False
        elif m.source == PLAYER and not (replied and is_ack(m.text)):
            waiting = True
    return replied and not waiting if any(m.source == PLAYER for m in messages) else True


def _first_waiting(messages: Sequence[Message]) -> int:
    answered = max((n for n, m in enumerate(messages) if m.source == STAFF), default=-1)
    waiting = (n for n, m in enumerate(messages) if n > answered and m.source == PLAYER and not is_ack(m.text))
    return next(waiting, 0)


def _starts_new(current: Sequence[Message], message: Message) -> bool:
    last = current[-1]
    gap = message.at - last.at
    if gap >= EPISODE_GAP or message.round_id != last.round_id:
        return True
    if message.source != PLAYER or not _answered(current) or is_ack(message.text):
        return False
    if last.source == PLAYER and is_ack(last.text):
        return gap >= ACK_GAP
    return gap >= ANSWERED_GAP


def split(messages: Sequence[Message]) -> list[list[Message]]:
    groups: list[list[Message]] = []
    for m in sorted(messages, key=lambda m: (m.at, m.id)):
        if not groups or _starts_new(groups[-1], m):
            groups.append([m])
        else:
            groups[-1].append(m)
    return groups


def key_terms(text: str, names: Sequence[str] = ()) -> set[str]:
    terms = {stem(w) for w in words(text) if len(w) >= MIN_TERM and w.isalpha()} - _COMMON
    terms |= {f"={a}" for a in abbreviations(text)}
    lowered = text.lower()
    terms |= {f"@{n.lower()}" for n in names if len(n) >= 3 and n.lower() in lowered}
    return terms


def _points_back(text: str) -> bool:
    said = words(text)
    if not said:
        return False
    if said[0] in _OPENERS or any(w in _ADDS for w in said):
        return True
    return any(w in _PRONOUNS for w in said) and not any(len(w) >= MIN_TERM and stem(w) not in _COMMON for w in said)


def _link_reason(episode: Sequence[Message], current: Sequence[Message], *, previous: bool, names: Sequence[str]) -> str | None:
    if current[0].at - episode[-1].at < LINK_GAP:
        return "сразу перед текущим"
    first = next((m for m in current if m.source == PLAYER), current[0])
    if previous and _points_back(first.text):
        return "сообщение отсылает к нему"
    shared = key_terms("\n".join(m.text for m in episode), names) & key_terms("\n".join(m.text for m in current), names)
    if shared:
        return "общее: " + ", ".join(sorted(t.lstrip("=@") for t in shared)[:3])
    return None


def build(
    owner: UUID,
    round_id: int | None,
    rows: Sequence[Mapping],
    *,
    previous: PreviousBriefing | None = None,
    names: Sequence[str] = (),
) -> Conversation:
    through = previous.through_message_id if previous else None
    groups = split([message_of(r, through=through) for r in rows])
    with_player = [n for n, g in enumerate(groups) if any(m.source == PLAYER for m in g)]
    at = with_player[-1] if with_player else None
    episodes = []
    for n, group in enumerate(groups):
        if n == at:
            status, link = CURRENT, None
        elif _answered(group):
            status = ANSWERED
            link = None
            if at is not None:
                link = "после текущего" if n > at else _link_reason(group, groups[at], previous=n == at - 1, names=names)
        else:
            status, link = OPEN, None
        episodes.append(Episode(f"e{n + 1}", tuple(group), status, link))
    return Conversation(owner, round_id, tuple(episodes), previous)


def _cut(text: str, limit: int) -> str:
    text = " ".join(text.split())
    return text if len(text) <= limit else text[: limit - 3].rstrip() + "..."


def episode_line(episode: Episode, clock) -> str:
    asked = next((m for m in episode.messages if m.source == PLAYER), episode.messages[0])
    reply = next((m for m in reversed(episode.messages) if m.source == STAFF), None)
    who = "игрок" if asked.source == PLAYER else "заметка админа" if asked.source == STAFF_INTERNAL else "админ"
    line = f'{clock(episode.messages[0].at)} {who}: "{_cut(asked.text, LINE_CHARS)}"'
    if reply is not None:
        line += f' / ответ: "{_cut(reply.text, LINE_CHARS)}"'
    return line


def message_json(m: Message, clock, safe) -> dict:
    out = {"t": clock(m.at), "from": m.source, "name": safe(m.name, 64), "text": safe(m.text, MAX_TEXT)}
    if m.new:
        out["new"] = True
    return out


def render(conversation: Conversation, clock, safe, *, limit: int = MAX_CHARS) -> str:
    kept: dict[str, list[dict]] = {}
    dropped: dict[str, int] = {}
    budget = limit
    for episode in conversation.episodes:
        if not episode.full:
            budget -= len(episode_line(episode, clock)) + 60
    order = sorted(
        (e for e in conversation.episodes if e.full),
        key=lambda e: (e.status != CURRENT, e.status != OPEN, -e.messages[-1].at.timestamp()),
    )
    for episode in order:
        lines: list[dict] = []
        for m in reversed(episode.shown):
            line = message_json(m, clock, safe)
            size = len(json.dumps(line, ensure_ascii=False)) + 2
            if size > budget and lines:
                break
            if size > budget and episode.status != CURRENT:
                break
            budget -= size
            lines.append(line)
        kept[episode.id] = lines[::-1]
        dropped[episode.id] = len(episode.messages) - len(lines)

    labels = {CURRENT: "текущий", OPEN: "ещё не отвечено", ANSWERED: "закрыт"}
    out = []
    for episode in conversation.episodes:
        item: dict = {"id": episode.id, "status": labels[episode.status]}
        if not episode.full:
            item["line"] = safe(episode_line(episode, clock), None)
        else:
            if episode.link:
                item["link"] = safe(episode.link, 80)
            if dropped[episode.id]:
                item["skipped"] = dropped[episode.id]
            item["messages"] = kept[episode.id]
        out.append(item)
    return "[\n" + ",\n".join(json.dumps(e, ensure_ascii=False) for e in out) + "\n]"


def full_episode(episode: Episode, clock, safe) -> str:
    return "\n".join(json.dumps(message_json(m, clock, safe), ensure_ascii=False) for m in episode.messages)

