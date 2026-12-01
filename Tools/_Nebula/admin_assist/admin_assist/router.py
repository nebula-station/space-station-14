from __future__ import annotations

from dataclasses import dataclass
from typing import Any, Protocol

from .jsonout import BadJson, list_of, read_object, text_of
from .kidmesh import ChatResult, KidMeshError
from .policy import plain
from .render import render_user_message, system_prompt
from .ticket import TicketContext

FEATURE = "ahelp_router"
MAX_TOKENS = 1000

MECHANICS, RULES, BUG, REQUEST, COMPLAINT, URGENT, ROUND_INFO, CHATTER, EMPTY = (
    "mechanics", "rules", "bug", "request", "complaint", "urgent", "round_info", "chatter", "empty",
)  # fmt: skip
KINDS = (MECHANICS, RULES, BUG, REQUEST, COMPLAINT, URGENT, ROUND_INFO, CHATTER, EMPTY)
QUESTIONS = (MECHANICS, RULES, ROUND_INFO)
COMPLAINTS = (COMPLAINT, URGENT)
IDLE = (CHATTER, EMPTY)


class Chat(Protocol):
    async def chat(self, feature: str, messages: list[dict[str, str]], **options: Any) -> ChatResult: ...


@dataclass(frozen=True)
class Route:
    kind: str
    open_item: str
    answered: bool = False
    related: tuple[str, ...] = ()
    queries: tuple[str, ...] = ()
    names: tuple[str, ...] = ()
    playbook: str | None = None
    reply: str | None = None
    model: str = ""
    cost_rub: float = 0.0


def parse_route(text: str) -> Route:
    data = read_object(text)
    kind = text_of(data.get("kind")).lower()
    if kind not in KINDS:
        raise BadJson(f"неизвестный вид {kind!r}")
    return Route(
        kind=kind,
        open_item=plain(text_of(data.get("open_item"))),
        answered=data.get("answered") is True,
        related=tuple(list_of(data.get("related"))),
        queries=tuple(list_of(data.get("queries"), 4)),
        names=tuple(list_of(data.get("names"))),
        playbook=text_of(data.get("playbook")) or None,
        reply=text_of(data.get("reply")) or None,
    )


async def route(llm: Chat, ctx: TicketContext, *, notes: str = "", playbooks: str = "", previous: str = "") -> Route:
    system = system_prompt("router")
    cost = 0.0
    problems: list[str] = []
    for tier in (None, "fallback"):
        user = render_user_message(
            ctx, logs=False, history=False, problems=problems,
            blocks=[("notes", notes), ("playbooks", playbooks), ("previous", previous)],
        )  # fmt: skip
        messages = [{"role": "system", "content": system}, {"role": "user", "content": user}]
        result = await llm.chat(FEATURE, messages, max_tokens=MAX_TOKENS, tier=tier)
        cost += result.cost_rub
        try:
            found = parse_route(result.text)
        except BadJson as e:
            problems = [str(e)]
            continue
        return Route(**{**found.__dict__, "model": result.model, "cost_rub": cost})
    raise KidMeshError(f"{FEATURE}: {problems[0]}")
