from __future__ import annotations

import asyncio
import json
import logging
import re
import time
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, replace
from typing import Any

from . import policy
from .branches import CARD_LABEL, LogBook, Task, _finish, checked, parse_answer, parse_bug, parse_complaint
from .conversation import Message
from .jsonout import BadJson, read_object, text_of
from .kidmesh import KidMeshError
from .render import MAX_MESSAGE_CHARS, safe, system_prompt
from .result import Briefing, Source, Step
from .router import BUG, COMPLAINTS, Chat
from .tools import Call, Toolbox, describe, link_of

log = logging.getLogger(__name__)

FEATURE = "ahelp_agent"
ASK_FEATURE = "ahelp_ask"
MAX_TOKENS = 2500
MAX_PARALLEL = 4
MAX_ASK_ANSWER = 1200
FINISH = "Бюджет исчерпан, инструменты больше недоступны. Отвечай тем, что есть, и скажи, что не проверено."
NO_SOURCE = "ответ не подтверждён источниками"

ANSWER_RESULT = """{"gist": "что хочет игрок", "found": true, "answer": "до 500 символов, со ссылками [K1] [L123]", "rule": null, "facts": [], "general": null, "confidence": "низкая | средняя | высокая", "draft": "... or null", "no_draft": null}"""
BUG_RESULT = """{"gist": "что сломано", "known": "K1 or null", "check": "что показала проверка, со ссылками", "repro": "что спросить", "confidence": "низкая | средняя | высокая", "draft": "... or null", "no_draft": null}"""
COMPLAINT_RESULT = """{"priority": "ВЫСОКИЙ | ОБЫЧНЫЙ | НИЗКИЙ", "type": "жалоба | признание | оспаривание | другое", "gist": "кто, что случилось, чего хочет игрок", "participants": "username (персонаж, должность, антаг: да/нет, жив/мёртв), ...", "logs": "что подтверждают логи, с [L#], или в логах подтверждений нет", "discrepancies": null, "rules": "п. N: \\"цитата\\" or явно применимого правила нет", "assessment": "скорее валидно | скорее нарушение | неясно, почему", "confidence": "низкая | средняя | высокая", "check": "1-3 проверки", "flags": null, "draft": "готовый ответ игроку", "no_draft": null}"""
TEXT_PROTOCOL = """Reply with one or more calls, each on its own line, and nothing else:
<tool name="kb_search">{"query": "..."}</tool>
When done, reply with:
<submit>{...}</submit>"""
NATIVE_PROTOCOL = "Use the provided functions. When done, reply with the JSON result as plain text and no function calls."

_TOOL = re.compile(r"<tool\s+name=[\"'](\w+)[\"']\s*>(.*?)</tool>", re.S)
_SUBMIT = re.compile(r"<submit>\s*(.*?)\s*(?:</submit>|$)", re.S)
_K_CITE = re.compile(r"\[(K\d{1,3})\]")
_L_CITE = re.compile(r"\bL(\d{1,9})\b")
_PATH_CITE = re.compile(r"\b([\w./-]+\.(?:cs|yml|ftl|xaml)):(\d+)")


class AgentFailed(Exception):
    ...


@dataclass(frozen=True)
class Inbox:
    messages: tuple[Message, ...] = ()
    hints: tuple[str, ...] = ()
    stopped: bool = False


@dataclass(frozen=True)
class Limits:
    calls: int
    time_s: float
    tokens: int
    protocol: str = "text"
    call_s: float = 30.0


@dataclass(frozen=True)
class Loop:
    value: Any
    problems: list[str]
    messages: list[dict[str, Any]]
    model: str
    cost_rub: float
    attempts: int


@dataclass(frozen=True)
class Answer:
    text: str
    sources: tuple[Source, ...]
    steps: tuple[Step, ...]
    cost_rub: float


Progress = Callable[[str], Awaitable[None]]
ReadInbox = Callable[[], Awaitable[Inbox]]
Parse = Callable[[dict], tuple[Any, list[str]]]


async def _no_progress(text: str) -> None:
    ...


async def _no_inbox() -> Inbox:
    return Inbox()


def read_calls(text: str) -> tuple[list[Call], list[str]]:
    calls, bad = [], []
    for name, body in _TOOL.findall(text):
        try:
            args = read_object(body.strip() or "{}")
        except BadJson:
            bad.append(f"{name}: аргументы не JSON")
            continue
        calls.append(Call(name, args))
    return calls, bad


def native_calls(raw: Sequence[dict]) -> tuple[list[tuple[str, Call]], list[str]]:
    calls, bad = [], []
    for item in raw:
        function = item.get("function") or {}
        try:
            args = read_object(function.get("arguments") or "{}")
        except BadJson:
            bad.append(f"{function.get('name')}: аргументы не JSON")
            args = {}
        calls.append((str(item.get("id") or f"call{len(calls)}"), Call(str(function.get("name")), args)))
    return calls, bad


def citation_problems(text: str, box: Toolbox) -> list[str]:
    problems = []
    if unknown := [c for c in _K_CITE.findall(text) if c not in box.cards]:
        problems.append("ссылки на источники, которых нет: " + ", ".join(dict.fromkeys(unknown)))
    if unknown := [n for n in _L_CITE.findall(text) if int(n) not in box.log_lines]:
        problems.append("ссылки на логи, которых нет: " + ", ".join(f"L{n}" for n in dict.fromkeys(unknown)))
    seen = "\n".join(box.seen_text)
    if unknown := [f"{p}:{n}" for p, n in _PATH_CITE.findall(text) if not re.search(re.escape(f"{p}:{n}") + r"(?!\d)", seen)]:
        problems.append("ссылки на код, которого не читали: " + ", ".join(dict.fromkeys(unknown)))
    return problems


def book_of(box: Toolbox) -> LogBook:
    lines = sorted(box.log_lines.items())
    return LogBook({f"L{n}": t for n, t in lines}, {f"L{n}": (n,) for n, _ in lines})


def steps_of(box: Toolbox) -> tuple[Step, ...]:
    steps = []
    for entry in box.audit:
        call = Call(entry["tool"], entry["args"])
        link, value = link_of(call)
        where = entry.get("filter") or {}
        steps.append(
            Step(
                describe(call) + ("" if entry["ok"] else " (ошибка)"), link if entry["ok"] else None, value,
                tuple(where.get("players") or ()), where.get("since"), where.get("until"),
            )  # fmt: skip
        )
    return tuple(steps)


def _card_sources(text: str, box: Toolbox) -> list[Source]:
    found = []
    for cite in dict.fromkeys(_K_CITE.findall(text)):
        if cite in box.cards:
            card = box.cards[cite]
            found.append(Source(cite, f"{CARD_LABEL.get(card.source, card.source)}: {card.title}", card.text))
    return found


def _submitted(raw: dict, task: Task, box: Toolbox) -> tuple[Briefing, list[str]]:
    if task.route.kind in COMPLAINTS:
        briefing, problems = parse_complaint(raw, task, box.cards, book_of(box))
    else:
        parse = parse_bug if task.route.kind == BUG else parse_answer
        briefing, problems = parse(raw, task, box.cards)
    body = "\n".join([briefing.gist, *(line.text for line in briefing.lines)])
    problems += [p for p in citation_problems(body, box) if p not in problems]
    logs = {f"L{n}": (int(n),) for n in _L_CITE.findall(body) if int(n) in box.log_lines}
    known = {s.id for s in briefing.sources}
    sources = [*briefing.sources, *(s for s in _card_sources(body, box) if s.id not in known)]
    proven = logs or _PATH_CITE.search(body) or any(a["ok"] and a["tool"] in ("player_info", "player_health", "player_inventory", "entity_inspect") for a in box.audit)
    if proven and briefing.draft is None and briefing.no_draft == NO_SOURCE:
        draft = policy.fix_quotes(text_of(raw.get("draft")))
        briefing = replace(briefing, draft=draft or None, no_draft=None)
        if draft:
            problems += task.draft_problems(draft)
    return replace(briefing, citations=logs, sources=tuple(sources)), problems


def _system(name: str, box: Toolbox, limits: Limits, *, result: str = "", rules: str = "") -> str:
    text = system_prompt(name, RULES=rules)
    text = text.replace("{{TOOLS}}", "\n".join(t.line() for t in box.available()))
    text = text.replace("{{PROTOCOL}}", NATIVE_PROTOCOL if limits.protocol == "native" else TEXT_PROTOCOL)
    return text.replace("{{RESULT}}", result)


async def loop(
    llm: Chat,
    feature: str,
    system: str,
    user: str,
    box: Toolbox,
    parse: Parse,
    limits: Limits,
    *,
    keys: Sequence[str],
    progress: Progress = _no_progress,
    inbox: ReadInbox = _no_inbox,
) -> Loop:
    native = limits.protocol == "native"
    tools = box.available()
    messages: list[dict[str, Any]] = [{"role": "system", "content": system}, {"role": "user", "content": user}]
    deadline = time.monotonic() + limits.time_s
    calls_left, spent, cost, asked_again, model = limits.calls, 0, 0.0, False, ""
    best: tuple[Any, list[str]] | None = None
    best_at, heard_at = -1, -1
    last_text = ""

    for turn in range(limits.calls + 3):
        news = await inbox()
        left = deadline - time.monotonic()
        if news.stopped:
            raise AgentFailed("остановлено админом")
        if news.messages:
            heard_at = turn
        if news.messages or news.hints:
            lines = [f"Новое сообщение игрока: {safe(m.text, MAX_MESSAGE_CHARS)}" for m in news.messages]
            lines += [f"Подсказка админа: {safe(h, 300)}" for h in news.hints]
            messages.append({"role": "user", "content": "\n".join(lines)})
        final = calls_left <= 0 or left <= 8 or spent >= limits.tokens
        if final:
            messages.append({"role": "user", "content": FINISH})
        try:
            result = await llm.chat(
                feature, messages, max_tokens=MAX_TOKENS, timeout=max(8.0, min(left, limits.call_s)),
                tools=[t.schema() for t in tools] if native and not final else None,
            )  # fmt: skip
        except KidMeshError as e:
            if best is not None:
                break
            raise AgentFailed(str(e)) from e
        spent += result.usage.prompt_tokens + result.usage.completion_tokens
        cost += result.cost_rub
        model, last_text = result.model, result.text

        pairs: list[tuple[str, Call]] = []
        bad: list[str] = []
        via_native = native and bool(result.tool_calls)
        if via_native:
            pairs, bad = native_calls(result.tool_calls)
            messages.append({"role": "assistant", "content": result.text, "tool_calls": list(result.tool_calls)})
        else:
            messages.append({"role": "assistant", "content": result.text})
            found, bad = read_calls(result.text)
            pairs = [(f"t{n}", c) for n, c in enumerate(found)]

        if not pairs or final:
            submit = _SUBMIT.search(result.text)
            try:
                raw = read_object(submit.group(1) if submit else result.text)
                if not any(k in raw for k in keys):
                    raise BadJson("нет результата")
            except BadJson as e:
                if final or asked_again:
                    break
                asked_again = True
                messages.append({"role": "user", "content": f"{e}. Вызови инструмент или пришли результат. " + "; ".join(bad)})
                continue
            value, problems = parse(raw)
            stale = best_at < heard_at
            if best is None or stale or (len(policy.hard(problems)), len(problems)) < (len(policy.hard(best[1])), len(best[1])):
                best, best_at = (value, problems), turn
            if not problems or asked_again or left <= 8:
                break
            asked_again = True
            messages.append({"role": "user", "content": "Результат не прошёл проверку, исправь и пришли снова: " + "; ".join(problems)})
            continue

        batch = pairs[: min(MAX_PARALLEL, calls_left)]
        for _, call in batch:
            await progress(describe(call))
        outcomes = await asyncio.gather(*(box.run(c) for _, c in batch))
        calls_left -= len(batch)
        if via_native:
            results = {i: o.text for (i, _), o in zip(batch, outcomes)}
            for call_id, _ in pairs:
                messages.append({"role": "tool", "tool_call_id": call_id, "content": results.get(call_id, "вызов не выполнен: лимит")})
        else:
            body = [
                f'<result name="{o.call.name}" args="{safe(json.dumps(o.call.args, ensure_ascii=False), 200)}">\n'
                f"{safe(o.text, None, keep_newlines=True)}\n</result>"
                for o in outcomes
            ]
            messages.append({"role": "user", "content": "\n".join([*body, *bad, f"Осталось вызовов: {calls_left}"])})

    if best is None:
        raise AgentFailed(f"нет результата: {last_text[:120]!r}")
    return Loop(best[0], best[1], messages, model, cost, 1 + asked_again)


async def run(
    llm: Chat,
    task: Task,
    box: Toolbox,
    limits: Limits,
    *,
    seed: str = "",
    progress: Progress = _no_progress,
    inbox: ReadInbox = _no_inbox,
) -> Briefing:
    complaint = task.route.kind in COMPLAINTS
    if complaint:
        system = _system("agent_complaint", box, limits, result=COMPLAINT_RESULT, rules=task.rules)
    else:
        system = _system("agent", box, limits, result=BUG_RESULT if task.route.kind == BUG else ANSWER_RESULT)
    done = await loop(
        llm, FEATURE, system, task.user(logs=False, history=complaint, sources=seed, tools=True), box,
        lambda raw: _submitted(raw, task, box), limits, keys=("answer", "check", "gist"), progress=progress, inbox=inbox,
    )  # fmt: skip
    briefing = _finish(done.value, task)
    serious = tuple(p for p in done.problems if "черновик" not in p and not p.startswith("слишком длинно"))
    briefing = replace(
        briefing, model=done.model, cost_rub=done.cost_rub, steps=steps_of(box), problems=serious, unreliable=bool(serious),
        prompts=(done.messages,), attempts=done.attempts,
    )  # fmt: skip
    return await checked(llm, briefing, book_of(box)) if complaint else briefing


async def ask(llm: Chat, user: str, box: Toolbox, limits: Limits, *, progress: Progress = _no_progress) -> Answer:
    def parse(raw: dict) -> tuple[str, list[str]]:
        text = policy.cut_at_sentence(policy.plain(text_of(raw.get("answer"))), MAX_ASK_ANSWER)
        problems = [] if text else ["нет ответа"]
        if policy.has_replacement_chars(text):
            problems.append("битые символы в тексте")
        if general := policy.plain(text_of(raw.get("general"))):
            text += f"\nОбщее SS14, по сборке не проверено: {policy.cut_at_sentence(general, 300)}"
        problems += citation_problems(text, box)
        return text, problems

    done = await loop(
        llm, ASK_FEATURE, _system("ask", box, limits), user, box, parse, limits, keys=("answer",), progress=progress
    )
    text = done.value
    if done.problems:
        text += "\nНенадёжно: " + "; ".join(done.problems)
    return Answer(text, tuple(_card_sources(text, box)), steps_of(box), done.cost_rub)
