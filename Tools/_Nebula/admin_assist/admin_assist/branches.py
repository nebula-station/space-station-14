from __future__ import annotations

import logging
import re
from collections.abc import Callable, Iterable, Sequence
from dataclasses import dataclass, replace

from . import policy
from .briefing import PRIORITIES, cited_ids, malformed_citations
from .conversation import Conversation
from .jsonout import BadJson, read_object, text_of
from .kidmesh import KidMeshError
from .knowledge import Card, Hit
from .knowledge.sources import FAQ, GUIDE, ISSUE, KEYBIND, LOCALE, PROTO, RULE
from .names import Names
from .render import COMPLAINT_VERSION, load_prompt, render_user_message, system_prompt
from .result import CLAIMS_MARK, LOGS_MARK, Briefing, Line, Source
from .router import BUG, CHATTER, COMPLAINT, EMPTY, REQUEST, URGENT, Chat, Route
from .ticket import TicketContext

log = logging.getLogger(__name__)

CONFIDENCE = ("низкая", "средняя", "высокая")
ASSESSMENTS = ("скорее валидно", "скорее нарушение", "неясно")
COMPLAINT_TYPES = ("жалоба", "признание", "оспаривание", "другое")
ACTIONS = ("respawn", "follow", "playerpanel", "logs")
TOTAL_LIMIT = {BUG: 900, REQUEST: 600, COMPLAINT: 1000, URGENT: 1000}
DEFAULT_LIMIT = 900
LIMITS = {
    "gist": 220, "answer": 500, "rule": 260, "facts": 220, "general": 200, "check": 400, "repro": 200, "policy": 200,
    "participants": 260, "logs": 380, "discrepancies": 220, "rules": 300, "assessment": 220, "checks": 220, "flags": 160,
}  # fmt: skip
CARD_LABEL = {
    FAQ: "FAQ", ISSUE: "известная проблема", LOCALE: "локаль", PROTO: "прототип",
    KEYBIND: "управление", GUIDE: "гайдбук", RULE: "правило",
}  # fmt: skip
NOT_FOUND = "в базе нет"

_SOURCE_CITE = re.compile(r"\[?\b([SK]\d{1,3})\b\]?")
_KILL = re.compile(r"\b(?:убил|добил)(?:а|и|о)?\b", re.I)
_CLAIM = re.compile(r"утвержда|спрашива|просит|хочет|говорит|пишет|по словам|жалуется|якобы|считает|сообщает", re.I)
_TO_DEAD = re.compile(r"to Dead\b|state .*Dead|мёртв|мертв", re.I)


@dataclass(frozen=True)
class LogBook:
    lines: dict[str, str]
    ids: dict[str, tuple[int, ...]]

    @classmethod
    def of(cls, ctx: TicketContext) -> LogBook:
        numbered = list(enumerate(ctx.logs, 1))
        return cls({f"L{n}": f"{line.time} {line.text}" for n, line in numbered}, {f"L{n}": line.log_ids for n, line in numbered})


@dataclass(frozen=True)
class Task:
    ctx: TicketContext
    conversation: Conversation | None
    route: Route
    rules: str = ""
    notes: str = ""
    playbook: str = ""
    previous: str = ""
    known_names: tuple[str, ...] = ()
    names: Names | None = None

    @property
    def author(self):
        return next((p for p in self.ctx.participants if p.is_author), None)

    def draft_problems(self, draft: str) -> list[str]:
        conversation = self.conversation
        own = [n for n in ((self.author.username, self.author.character) if self.author else ()) if n]
        names = [n for p in self.ctx.participants if not p.is_author for n in (p.username, p.character) if n]
        names += [n for n in self.known_names if n not in names and n not in own]
        if conversation is not None:
            players = [m.text for m in conversation.messages if m.source == "player"]
            public = [m.text for m in conversation.messages if m.source != "staff_internal"]
            internal = conversation.internal_texts
        else:
            players = [m.text for m in self.ctx.messages if not m.is_admin]
            public = [m.text for m in self.ctx.messages if not m.admin_only]
            internal = tuple(m.text for m in self.ctx.messages if m.admin_only)
        return policy.draft_problems(
            draft, kind=self.route.kind, internal=internal, player_texts=players, public_texts=public, names=names, own=own
        )

    def user(self, *, logs: bool, history: bool = False, sources: str = "", problems: Sequence[str] = (), tools: bool = False) -> str:
        blocks = [("sources", sources), ("notes", self.notes), ("playbook", self.playbook), ("previous", self.previous)]
        text = render_user_message(self.ctx, logs=logs, history=history, blocks=blocks, problems=problems, tools=tools)
        return f"{text}\nОткрытый вопрос: {self.route.open_item or 'не определён'}"


def card_line(card: Card, cite: str) -> str:
    label = CARD_LABEL.get(card.source, card.source)
    if card.source in (FAQ, ISSUE) and not card.checked:
        label += ", по словам админа"
    if card.fork and card.source in (PROTO, GUIDE, LOCALE):
        label += ", контент сервера"
    return f"[{cite}] ({label}) {card.title}: {' / '.join(card.text.splitlines())}"


def render_sources(hits: Sequence[Hit], *, limit: int = 6000) -> tuple[str, dict[str, Card]]:
    cards: dict[str, Card] = {}
    lines, used = [], 0
    for hit in hits:
        cite = f"S{len(cards) + 1}"
        line = card_line(hit.card, cite)
        if used + len(line) > limit:
            break
        used += len(line)
        cards[cite] = hit.card
        lines.append(line)
    return "\n".join(lines), cards


def source_of(cite: str, card: Card) -> Source:
    return Source(cite, f"{CARD_LABEL.get(card.source, card.source)}: {card.title}", card.text)


def cited_sources(text: str) -> list[str]:
    return list(dict.fromkeys(_SOURCE_CITE.findall(text)))


def _field(data: dict, key: str, limit_key: str | None = None) -> str:
    return policy.cut_at_sentence(policy.plain(text_of(data.get(key))), LIMITS[limit_key or key])


def _confidence(data: dict) -> str | None:
    value = text_of(data.get("confidence")).lower()
    return value if value in CONFIDENCE else None


def _draft(data: dict, key: str, task: Task, problems: list[str]) -> str | None:
    draft = policy.fix_quotes(text_of(data.get(key)))
    if not draft:
        return None
    problems += task.draft_problems(draft)
    return draft


def final_draft(draft: str | None, task: Task) -> str | None:
    if not draft:
        return None
    draft = policy.cut_at_sentence(policy.plain(draft), policy.MAX_DRAFT)
    return None if task.draft_problems(draft) else draft


def _finish(briefing: Briefing, task: Task) -> Briefing:
    draft, draft_no = final_draft(briefing.draft, task), final_draft(briefing.draft_no, task)
    reason = briefing.no_draft
    if briefing.draft and not draft:
        reason = "черновик не прошёл проверку: " + "; ".join(task.draft_problems(policy.plain(briefing.draft)))
    return replace(briefing, draft=draft, draft_no=draft_no, no_draft=None if draft else reason)


def _broken(texts: Iterable[str]) -> list[str]:
    return ["битые символы в тексте"] if any(policy.has_replacement_chars(t) for t in texts) else []


def _too_long(raw: dict, kind: str) -> list[str]:
    keys = [k for k in raw if k not in ("draft", "draft_no", "no_draft")]
    total = sum(len(text_of(raw[k])) for k in keys)
    limit = TOTAL_LIMIT.get(kind, DEFAULT_LIMIT)
    return [f"слишком длинно: {total} символов, нужно до {limit}"] if total > limit * 1.15 else []


def misnamed(task: Task, text: str, cards: dict[str, Card]) -> list[tuple[str, str]]:
    if task.names is None or not text:
        return []
    said = " ".join(m.text for m in task.conversation.messages) if task.conversation else ""
    return task.names.suspects(text, [f"{c.title} {c.text}" for c in cards.values()], said)


def _check_names(task: Task, cards: dict[str, Card], answer: str, draft: str | None, problems: list[str]) -> str | None:
    wrong = misnamed(task, f"{answer}\n{draft or ''}", cards)
    for word, name in wrong:
        problems.append(f'в сборке нет "{word}", в источниках есть "{name}": проверь название и перепиши')
    if wrong and draft:
        return "название не совпадает с источником: " + ", ".join(f'"{w}" (в источнике "{n}")' for w, n in wrong)
    return None


def parse_answer(raw: dict, task: Task, cards: dict[str, Card]) -> tuple[Briefing, list[str]]:
    problems = [*_too_long(raw, task.route.kind), *_broken([text_of(v) for v in raw.values()])]
    answer = _field(raw, "answer")
    found = raw.get("found") is not False
    if unknown := [c for c in cited_sources(answer) if c not in cards]:
        problems.append("ссылки на источники, которых нет: " + ", ".join(unknown))
    if not answer:
        problems.append("нет ответа")
    confidence = _confidence(raw) or "низкая"
    used = [c for c in cited_sources(answer) if c in cards]
    if used and all(not cards[c].checked for c in used) and confidence == "высокая":
        confidence = "средняя"
    if task.route.kind == "mechanics" and not used:
        confidence = "низкая"
    general = _field(raw, "general")
    lines = [Line("Ответ", answer if found else f"{NOT_FOUND}. {answer}".strip())] if answer else []
    if rule := _field(raw, "rule"):
        lines.append(Line("Правило", rule))
    if facts := _field(raw, "facts"):
        lines.append(Line("Факты", facts))
    if general:
        lines.append(Line("Общее SS14, по сборке не проверено", general))
        if not used:
            confidence = "низкая"
    draft = _draft(raw, "draft", task, problems) if found else None
    reason = text_of(raw.get("no_draft")) or (None if found else "ответа нет в базе")
    if draft and task.route.kind == "mechanics" and not used:
        author_known = bool(task.author and (task.author.job or task.author.objectives))
        if not author_known and "?" not in draft:
            draft, reason = None, "ответ не подтверждён источниками"
    if wrong_name := _check_names(task, cards, answer, draft, problems):
        draft, reason = None, wrong_name
    briefing = Briefing(
        kind=task.route.kind,
        gist=_field(raw, "gist") or task.route.open_item,
        lines=tuple(lines),
        type="вопрос",
        confidence=confidence,
        draft=draft,
        no_draft=policy.plain(reason) if reason else None,
        sources=tuple(source_of(c, cards[c]) for c in used),
    )
    return briefing, problems


def parse_bug(raw: dict, task: Task, cards: dict[str, Card]) -> tuple[Briefing, list[str]]:
    problems = [*_too_long(raw, BUG), *_broken([text_of(v) for v in raw.values()])]
    check = _field(raw, "check")
    known = next(iter(_SOURCE_CITE.findall(text_of(raw.get("known")))), None)
    cites = [*([known] if known else []), *cited_sources(check)]
    if unknown := [c for c in cites if c not in cards]:
        problems.append("ссылки на источники, которых нет: " + ", ".join(unknown))
    lines = []
    if known in cards and cards[known].source == ISSUE:
        lines.append(Line("Известная проблема", f"{cards[known].title}. {cards[known].text} [{known}]".strip()))
    else:
        lines.append(Line("Известная проблема", "совпадений нет"))
    if check:
        lines.append(Line("Проверка", check))
    if repro := _field(raw, "repro"):
        lines.append(Line("Уточнить", repro))
    used = [c for c in dict.fromkeys(cites) if c in cards]
    draft = _draft(raw, "draft", task, problems)
    reason = policy.plain(text_of(raw.get("no_draft"))) or None
    if wrong_name := _check_names(task, cards, check, draft, problems):
        draft, reason = None, wrong_name
    briefing = Briefing(
        kind=BUG,
        gist=_field(raw, "gist") or task.route.open_item,
        lines=tuple(lines),
        type="баг",
        confidence=_confidence(raw) or "низкая",
        draft=draft,
        no_draft=reason,
        sources=tuple(source_of(c, cards[c]) for c in used),
    )
    return briefing, problems


def parse_request(raw: dict, task: Task, cards: dict[str, Card]) -> tuple[Briefing, list[str]]:
    problems = [*_too_long(raw, REQUEST), *_broken([text_of(v) for v in raw.values()])]
    lines = []
    if facts := _field(raw, "facts"):
        lines.append(Line("Факты", facts))
    if rule := _field(raw, "policy"):
        lines.append(Line("Порядок", rule))
    action = None
    if isinstance(raw.get("action"), dict):
        kind = text_of(raw["action"].get("kind")).lower()
        if kind in ACTIONS:
            names = {p.username.lower(): p.username for p in task.ctx.participants}
            named = text_of(raw["action"].get("player")).lower()
            player = names.get(named) if named else (task.author.username if task.author else "")
            if player is None:
                problems.append(f"действие для игрока не из тикета: {named[:40]}")
            else:
                action = {"kind": kind, "player": player}
    briefing = Briefing(
        kind=REQUEST,
        gist=_field(raw, "gist") or task.route.open_item,
        lines=tuple(lines),
        type="просьба",
        action=action,
    )
    return briefing, problems


def _sentences(text: str) -> list[str]:
    return [s for s in re.split(r"(?<=[.!?;\]])\s+(?=[^\[])", text) if s.strip()]


def unsupported_kills(texts: Iterable[str], book: LogBook) -> list[str]:
    by_id = book.lines
    problems = []
    for text in texts:
        for sentence in _sentences(text):
            if not _KILL.search(sentence) or _CLAIM.search(sentence):
                continue
            if not any(_TO_DEAD.search(by_id.get(c, "")) for c in cited_ids(sentence)):
                problems.append(f'глагол убийства без строки с переходом в Dead: "{sentence[:80]}"')
    return problems


def parse_complaint(
    raw: dict, task: Task, cards: dict[str, Card], book: LogBook | None = None
) -> tuple[Briefing, list[str]]:
    book = book or LogBook.of(task.ctx)
    problems = [*_too_long(raw, COMPLAINT), *_broken([text_of(v) for v in raw.values()])]
    values = {k: _field(raw, k) for k in ("gist", "participants", "logs", "discrepancies", "rules", "assessment", "flags")}
    values["check"] = _field(raw, "check", "checks")
    everything = "\n".join(values.values())
    valid = book.lines
    if unknown := [c for c in cited_ids(everything) if c not in valid]:
        problems.append("ссылки на логи, которых нет: " + ", ".join(unknown))
    if malformed := malformed_citations(everything):
        problems.append("ссылки на логи, которые не удалось прочитать: " + ", ".join(malformed))
    priority = text_of(raw.get("priority")).upper()
    if task.route.kind == URGENT:
        priority = "ВЫСОКИЙ"
    elif priority not in PRIORITIES:
        problems.append("нет приоритета")
        priority = None
    problems += unsupported_kills([values["gist"], values["logs"]], book)
    kind = text_of(raw.get("type")).lower()
    confidence = _confidence(raw)
    assessment = values["assessment"]
    if assessment and not assessment.lower().startswith(ASSESSMENTS):
        problems.append("оценка не из списка")
    if assessment and confidence:
        assessment = f"{assessment.rstrip('.')}; уверенность: {confidence}"
    labelled = (
        ("Участники", values["participants"], None),
        ("Логи", values["logs"] or "в логах подтверждений нет", LOGS_MARK),
        ("Расхождения", values["discrepancies"], CLAIMS_MARK),
        ("Правила", values["rules"], None),
        ("Оценка", assessment, None),
        ("Проверить", values["check"], None),
        ("Флаги", values["flags"], None),
    )
    lines = tuple(Line(label, text, mark) for label, text, mark in labelled if text)
    briefing = Briefing(
        kind=task.route.kind,
        gist=values["gist"] or task.route.open_item,
        lines=lines,
        type=kind if kind in COMPLAINT_TYPES else "жалоба",
        priority=priority,
        confidence=confidence,
        draft=_draft(raw, "draft", task, problems),
        no_draft=policy.plain(text_of(raw.get("no_draft"))) or None,
        citations={c: book.ids[c] for c in cited_ids(everything) if c in valid},
    )
    return briefing, problems


Parse = Callable[[dict, Task, dict[str, Card]], tuple[Briefing, list[str]]]


async def _ask(
    llm: Chat,
    feature: str,
    system: str,
    task: Task,
    parse: Parse,
    *,
    cards: dict[str, Card],
    sources: str,
    logs: bool,
    history: bool = False,
    max_tokens: int,
) -> Briefing:
    best: tuple[int, Briefing, list[str]] | None = None
    problems: list[str] = []
    cost, attempts, prompts, tier = 0.0, 0, [], None
    for attempt in (1, 2):
        user = task.user(logs=logs, history=history, sources=sources, problems=problems)
        messages = [{"role": "system", "content": system}, {"role": "user", "content": user}]
        try:
            result = await llm.chat(feature, messages, max_tokens=max_tokens, tier=tier)
        except KidMeshError:
            if best is None:
                raise
            break
        attempts = attempt
        cost += result.cost_rub
        prompts.append([*messages, {"role": "assistant", "content": result.text}])
        try:
            briefing, problems = parse(read_object(result.text), task, cards)
        except BadJson as e:
            problems, tier = [str(e)], "fallback"
            continue
        tier = None
        briefing = replace(briefing, model=result.model)
        badness = 10 * len(policy.hard(problems)) + len(problems)
        if best is None or badness < best[0]:
            best = (badness, briefing, problems)
        if not problems:
            break
    if best is None:
        raise KidMeshError(f"{feature}: {problems[0] if problems else 'нет ответа'}")
    _, briefing, problems = best
    briefing = _finish(briefing, task)
    serious = tuple(p for p in problems if "черновик" not in p and not p.startswith("слишком длинно"))
    return replace(
        briefing, attempts=attempts, cost_rub=cost, prompts=tuple(prompts), problems=serious, unreliable=bool(serious)
    )


async def answer(llm: Chat, task: Task, hits: Sequence[Hit], *, max_tokens: int) -> Briefing:
    sources, cards = render_sources(hits)
    return await _ask(
        llm, "ahelp_answer", system_prompt("answer", RULES=task.rules), task, parse_answer,
        cards=cards, sources=sources, logs=False, max_tokens=max_tokens,
    )  # fmt: skip


async def bug(llm: Chat, task: Task, hits: Sequence[Hit], *, max_tokens: int, extra: str = "") -> Briefing:
    sources, cards = render_sources(hits)
    return await _ask(
        llm, "ahelp_bug", system_prompt("bug"), task, parse_bug,
        cards=cards, sources="\n".join(t for t in (sources, extra) if t), logs=False, max_tokens=max_tokens,
    )  # fmt: skip


async def request(llm: Chat, task: Task, *, max_tokens: int) -> Briefing:
    return await _ask(
        llm, "ahelp_request", system_prompt("request"), task, parse_request,
        cards={}, sources="", logs=False, max_tokens=max_tokens,
    )  # fmt: skip


CLAIM_PAD = 6
CLAIM_LINES = 80


def _claim_lines(book: LogBook, cited: list[str]) -> list[str]:
    order = list(book.lines)
    at = sorted(order.index(c) for c in cited if c in book.lines)
    if not at:
        return []
    span = order[max(0, at[0] - CLAIM_PAD) : at[-1] + CLAIM_PAD + 1]
    if len(span) > CLAIM_LINES:
        wanted = {order[i] for i in at}
        span = [k for k in span if k in wanted] + [k for k in span if k not in wanted][: CLAIM_LINES - len(wanted)]
        span.sort(key=order.index)
    marked = set(cited)
    return [f"{'*' if k in marked else ' '}[{k}] {book.lines[k]}" for k in span]


async def claim_check(llm: Chat, briefing: Briefing, book: LogBook) -> list[str] | None:
    cited = [c for c in briefing.citations]
    if not cited:
        return []
    logs = "\n".join(_claim_lines(book, cited))
    claims = "\n".join([briefing.gist, *(line.text for line in briefing.lines if line.label in ("Логи", "Расхождения", "Оценка"))])
    who = next((line.text for line in briefing.lines if line.label == "Участники"), "нет данных")
    messages = [
        {"role": "system", "content": load_prompt("claim_check")},
        {"role": "user", "content": f"Кто есть кто (справка, её не проверяй): {who}\n\nСтроки логов:\n{logs}\n\nБрифинг:\n{claims}"},
    ]
    try:
        result = await llm.chat("claim_check", messages, max_tokens=600)
        items = read_object(result.text).get("unsupported")
    except (KidMeshError, BadJson) as e:
        log.warning("claim check unavailable: %s", e)
        return None
    if not isinstance(items, list):
        log.warning("claim check returned no unsupported list")
        return None
    found = []
    for item in items:
        if not (isinstance(item, dict) and text_of(item.get("text")) and text_of(item.get("why"))):
            log.warning("claim check returned a malformed item")
            return None
        found.append(policy.plain(f'"{text_of(item["text"])[:100]}": {text_of(item["why"])[:140]}'))
    return found[:3]


async def complaint(llm: Chat, task: Task, *, max_tokens: int) -> Briefing:
    system = system_prompt("complaint", COMPLAINT_VERSION, RULES=task.rules)
    briefing = await _ask(
        llm, "ahelp_complaint", system, task, parse_complaint,
        cards={}, sources="", logs=True, history=True, max_tokens=max_tokens,
    )  # fmt: skip
    return await checked(llm, briefing, LogBook.of(task.ctx))


async def checked(llm: Chat, briefing: Briefing, book: LogBook) -> Briefing:
    wrong = await claim_check(llm, briefing, book)
    if wrong is None:
        line = Line("Проверка", "не выполнена, утверждения не сверены с логами")
        return replace(briefing, lines=(*briefing.lines, line), problems=(*briefing.problems, "проверка не выполнена"))
    if not wrong:
        return briefing
    line = Line("Логи этого не показывают", "; ".join(wrong))
    return replace(
        briefing, lines=(*briefing.lines, line), unreliable=True, problems=(*briefing.problems, "проверка утверждений"),
        draft=None, draft_no=None, no_draft="разбор не прошёл проверку по логам" if briefing.draft else briefing.no_draft,
    )


def idle(task: Task) -> Briefing:
    kind = task.route.kind
    text = "проблема ещё не описана, игрок ждёт" if kind == EMPTY else "не требует разбора"
    briefing = Briefing(kind=kind, gist=text, type="другое", model=task.route.model)
    if kind == CHATTER and task.route.reply:
        briefing = replace(briefing, draft=task.route.reply)
    return _finish(briefing, task)


def from_faq(card: Card, task: Task) -> Briefing:
    draft = card.text if len(card.text) <= policy.MAX_DRAFT else None
    if draft and draft[-1] not in ".!?":
        draft += "."
    briefing = Briefing(
        kind=task.route.kind,
        gist=task.route.open_item or card.title,
        lines=(Line("Ответ", f"{card.text} [S1]"),),
        type="вопрос",
        confidence="высокая",
        draft=draft,
        sources=(source_of("S1", card),),
        model=task.route.model,
    )
    return _finish(briefing, task)
