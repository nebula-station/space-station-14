from __future__ import annotations

import asyncio
import json
import logging
import re
import shutil
import time
from collections.abc import Callable, Mapping, Sequence
from dataclasses import dataclass, field
from datetime import datetime, timedelta
from pathlib import Path
from typing import Any
from uuid import UUID

from .branches import card_line
from .context import _tier, clean_log_message, is_excluded
from .conversation import Conversation, full_episode
from .db import MAX_LOG_ROWS, GameDb
from .history import build_history
from .jsonout import text_of
from .kidmesh import KidMeshError
from .knowledge import Card, Knowledge
from .knowledge.sources import compact
from .live import LiveApi
from .logtypes import LogImpact, LogType
from .recipes import recipe_for, uplink_info
from .render import STATE_RU, load_prompt, safe
from .roster import RosterPlayer, RoundState
from .router import BUG, COMPLAINT, MECHANICS, REQUEST, ROUND_INFO, RULES, URGENT
from .stems import stem, words

log = logging.getLogger(__name__)

PUBLIC, ROUND, STAFF = "public", "round", "staff"
MAX_RESULT = 2000
MAX_LOGS = 40
MAX_CODE_LINES = 150
MAX_HITS = 30
MAX_SPAN = timedelta(minutes=30)
CODE_SUFFIXES = (".cs", ".yml", ".ftl", ".xaml")
CODE_DIRS = ("Content.Shared", "Content.Server", "Content.Client", "Content.Goobstation.Shared", "Resources/Prototypes")

ALL = frozenset((MECHANICS, RULES, BUG, REQUEST, COMPLAINT, URGENT, ROUND_INFO))
QUESTION_OR_BUG = frozenset((MECHANICS, RULES, ROUND_INFO, BUG))
ASK = "ask"
LIVE_NEEDS = ("live", "liveapi")
ADMINHELP, LOGS, VIEWNOTES = "ADMINHELP", "LOGS", "VIEWNOTES"
MAX_DIGEST_LINES = 400
DEATH_LINES = 10
MAX_DIGEST_CHARS = 24_000
LOG_KINDS = frozenset((BUG, RULES, COMPLAINT, URGENT))
COMPLAINT_KINDS = frozenset((COMPLAINT, URGENT))


DIGEST_PROMPT = "log_digest"


async def digest(llm: Any, question: str, lines: Sequence[str]) -> str:
    messages = [
        {"role": "system", "content": load_prompt(DIGEST_PROMPT)},
        {"role": "user", "content": f"Вопрос: {question}\n\nЛоги:\n" + "\n".join(lines)},
    ]
    try:
        return (await llm.chat("log_digest", messages, max_tokens=900, timeout=25.0)).text
    except KidMeshError as e:
        raise ToolError(f"разбор логов недоступен: {e}") from None


def live_item(item: Mapping[str, Any]) -> str:
    line = f"{item.get('Slot') or '-'}: {item.get('Name')} ({item.get('Prototype')}) [n{item.get('Entity')}]"
    return line + (f", {item['Distance']:.0f} м" if item.get("Distance") is not None else "")


class ToolError(Exception):
    ...


@dataclass(frozen=True)
class Tool:
    name: str
    description: str
    params: Mapping[str, str]
    required: tuple[str, ...]
    sensitivity: str
    kinds: frozenset[str]
    needs: str = ""
    flag: str = ADMINHELP

    def schema(self) -> dict:
        properties = {}
        for key, text in self.params.items():
            kind = "integer" if key in ("from_line", "to_line", "days") else "string"
            properties[key] = {"type": kind, "description": text}
        return {
            "type": "function",
            "function": {
                "name": self.name,
                "description": self.description,
                "parameters": {"type": "object", "properties": properties, "required": list(self.required)},
            },
        }

    def line(self) -> str:
        args = ", ".join(f"{k}{'' if k in self.required else '?'}: {v}" for k, v in self.params.items())
        return f"- {self.name}({args}): {self.description}"


TOOLS = (
    Tool("kb_search", "Search FAQ, known issues, prototypes, locale, guidebook, rules and keybinds of this build.",
         {"query": "Russian or English words"}, ("query",), PUBLIC, ALL, "kb"),
    Tool("proto_get", "A prototype with parents merged.", {"id": "prototype id"}, ("id",), PUBLIC, QUESTION_OR_BUG, "kb"),
    Tool("loc_search", "Exact text as seen in game: locale strings and prototype messages with their keys.",
         {"text": "fragment of the text"}, ("text",), PUBLIC, QUESTION_OR_BUG, "kb"),
    Tool("recipe_for", "Which lathe, craft, reaction, cooking or cargo order makes an item, with research and materials.",
         {"item": "prototype id or Russian name"}, ("item",), PUBLIC, QUESTION_OR_BUG, "kb"),
    Tool("uplink_info", "Cost, category and conditions of an item in uplinks and other stores.",
         {"item": "prototype id or Russian name"}, ("item",), PUBLIC, QUESTION_OR_BUG, "kb"),
    Tool("code_search", "Regex search in the game's source code.",
         {"pattern": "regex", "glob": "file glob like *.cs"}, ("pattern",), PUBLIC, QUESTION_OR_BUG, "source"),
    Tool("code_read", "Read up to 150 lines of a source file.",
         {"path": "path from code_search", "from_line": "first line", "to_line": "last line"}, ("path",), PUBLIC, QUESTION_OR_BUG, "source"),
    Tool("ahelp_episode", "Full messages of a collapsed episode of this channel.", {"id": "episode id like e2"}, ("id",), ROUND, ALL),
    Tool("ahelp_past", "Past player questions and the staff answer that followed.",
         {"query": "words", "days": "how far back, up to 30"}, ("query",), STAFF, QUESTION_OR_BUG),
    Tool("round_info", "Mode, map, state, duration, online, message of the day.", {}, (), PUBLIC, ALL, "live"),
    Tool("player_find", "Find a player by username, character, or job.", {"text": "name or job"}, ("text",), ROUND, ALL, "live"),
    Tool("player_info", "Job, antag, objectives, state, staff flag of a player.", {"player": "username"}, ("player",), ROUND, ALL, "live"),
    Tool("logs_search", "Admin log lines of this round.",
         {"players": "usernames separated by commas", "text": "substring", "since": "round time HH:MM:SS", "until": "round time HH:MM:SS",
          "impact": "low, medium, high or extreme"}, (), ROUND, LOG_KINDS, "round", LOGS),
    Tool("death_chain", "Every change of a player to Critical or Dead with what happened just before.",
         {"player": "username"}, ("player",), ROUND, COMPLAINT_KINDS, "round", LOGS),
    Tool("logs_investigate", "Read many log lines at once and get a short cited summary. Use for a busy time window.",
         {"question": "what to find out", "players": "usernames separated by commas", "since": "round time HH:MM:SS", "until": "round time HH:MM:SS"},
         ("question", "players"), ROUND, COMPLAINT_KINDS, "digest", LOGS),
    Tool("player_inventory", "What a player wears, holds and has at the top of their bags right now.",
         {"player": "username"}, ("player",), ROUND, frozenset((BUG, REQUEST, COMPLAINT, URGENT)), "liveapi"),
    Tool("player_health", "Damage, bleeding, blood, temperature and diseases of a player right now.",
         {"player": "username"}, ("player",), ROUND, frozenset((MECHANICS, BUG, COMPLAINT, URGENT)), "liveapi"),
    Tool("entity_inspect", "Prototype and key component state of one entity by its net id from player_inventory or nearby.",
         {"entity": "net entity id"}, ("entity",), ROUND, frozenset((BUG, MECHANICS)), "liveapi"),
    Tool("nearby", "Players and notable entities around a player right now.",
         {"player": "username", "radius": "up to 15 tiles"}, ("player",), ROUND, COMPLAINT_KINDS, "liveapi"),
    Tool("chat_log", "What a player said (say, whisper, radio, OOC, LOOC).",
         {"player": "username", "since": "round time HH:MM:SS", "until": "round time HH:MM:SS"}, ("player",), ROUND, COMPLAINT_KINDS, "round", LOGS),
    Tool("player_record", "Notes, bans, watchlist and account matches of a player.", {"player": "username"}, ("player",), STAFF, COMPLAINT_KINDS, "", VIEWNOTES),
)  # fmt: skip
BY_NAME = {t.name: t for t in TOOLS}


@dataclass(frozen=True)
class Call:
    name: str
    args: dict[str, Any]

    @property
    def key(self) -> str:
        return f"{self.name}:{json.dumps(self.args, ensure_ascii=False, sort_keys=True)}"


@dataclass(frozen=True)
class Outcome:
    call: Call
    text: str
    ok: bool = True
    repeated: bool = False


def cap(lines: Sequence[str], limit: int = MAX_RESULT) -> str:
    out, used = [], 0
    for n, line in enumerate(lines):
        line = line if len(line) <= 600 else line[:597] + "..."
        if used + len(line) + 1 > limit - 40:
            out.append(f"... ещё {len(lines) - n} строк, уточни фильтр")
            break
        out.append(line)
        used += len(line) + 1
    return "\n".join(out) or "ничего не найдено"


def describe(call: Call) -> str:
    args = call.args
    pick = {
        "kb_search": ("Ищу в базе знаний: {}", "query"), "proto_get": ("Открываю прототип {}", "id"),
        "loc_search": ("Ищу текст в локали: {}", "text"), "recipe_for": ("Смотрю рецепты: {}", "item"),
        "uplink_info": ("Смотрю аплинк: {}", "item"), "code_search": ("Ищу в коде: {}", "pattern"),
        "code_read": ("Читаю код {}", "path"), "ahelp_episode": ("Перечитываю эпизод {}", "id"),
        "ahelp_past": ("Ищу похожие прошлые тикеты: {}", "query"), "player_find": ("Ищу игрока: {}", "text"),
        "player_info": ("Проверяю роль и антага: {}", "player"), "logs_search": ("Ищу в логах: {}", "players"),
        "death_chain": ("Смотрю, как погиб {}", "player"), "chat_log": ("Читаю чат {}", "player"),
        "player_record": ("Смотрю историю наказаний {}", "player"), "round_info": ("Смотрю, что идёт в раунде", ""),
        "logs_investigate": ("Разбираю логи: {}", "question"), "player_inventory": ("Смотрю инвентарь {}", "player"),
        "player_health": ("Смотрю здоровье {}", "player"), "entity_inspect": ("Осматриваю предмет {}", "entity"),
        "nearby": ("Смотрю, кто рядом с {}", "player"),
    }  # fmt: skip
    label, key = pick.get(call.name, (call.name + ": {}", ""))
    parts = [text_of(args.get(key))] if key and args.get(key) else []
    if call.name == "logs_search":
        parts += [f'"{text_of(args["text"])}"'] if args.get("text") else []
    if args.get("since") or args.get("until"):
        parts.append(f"с {text_of(args.get('since')) or 'начала'} до {text_of(args.get('until')) or 'конца'}")
    if not parts:
        return label.replace(": {}", "").replace(" {}", "")
    return label.format(" ".join(parts))[:160]


def link_of(call: Call) -> tuple[str | None, str]:
    if call.name in ("logs_search", "death_chain", "chat_log", "logs_investigate"):
        return "logs", ""
    if call.name == "code_read":
        line = text_of(call.args.get("from_line"))
        return "code", text_of(call.args.get("path")) + (f"#L{line}" if line.isdigit() else "")
    if call.name == "proto_get":
        return "proto", text_of(call.args.get("id"))
    return None, ""


@dataclass
class Toolbox:
    kind: str
    owner: UUID
    round_id: int | None
    conversation: Conversation
    game: GameDb
    kb: Knowledge | None = None
    roster: RoundState | None = None
    source_dir: Path | None = None
    zero: datetime | None = None
    scope_server_id: int | None = None
    server_id: int | None = None
    erp_text: bool = False
    flags: frozenset[str] | None = None
    live: LiveApi | None = None
    llm: Any = None
    recorded: Mapping[str, str] | None = None
    now: Callable[[], datetime] = field(default=lambda: datetime.now().astimezone())
    cards: dict[str, Card] = field(default_factory=dict)
    log_lines: dict[int, str] = field(default_factory=dict)
    seen_text: list[str] = field(default_factory=list)
    audit: list[dict[str, Any]] = field(default_factory=list)
    _cache: dict[str, tuple[str, bool]] = field(default_factory=dict)
    _filters: dict[str, dict[str, Any]] = field(default_factory=dict)

    @property
    def log_ids(self) -> set[int]:
        return set(self.log_lines)

    def available(self) -> list[Tool]:
        have = {
            "": True,
            "kb": self.kb is not None,
            "live": self.roster is not None,
            "source": self.source_dir is not None,
            "round": self.round_id is not None,
            "digest": self.round_id is not None and self.llm is not None,
            "liveapi": self.live is not None or self.recorded is not None,
        }
        if self.recorded is not None:
            have["live"] = True
        if self.flags is not None:
            return [t for t in TOOLS if t.flag in self.flags and have[t.needs]]
        return [t for t in TOOLS if self.kind in t.kinds and have[t.needs]]

    async def run(self, call: Call) -> Outcome:
        started = time.monotonic()
        allowed = {t.name for t in self.available()}
        repeated = call.key in self._cache
        ok = True
        if repeated:
            text, ok = self._cache[call.key]
            text = "(этот вызов уже был, результат тот же)\n" + text
        elif call.name not in allowed:
            ok, text = False, f"инструмент {call.name!r} недоступен для этого вида тикета"
        else:
            tool = BY_NAME[call.name]
            missing = [k for k in tool.required if not text_of(call.args.get(k))]
            unknown = [k for k in call.args if k not in tool.params]
            if missing or unknown:
                ok, text = False, f"неверные аргументы: нет {missing}, лишние {unknown}"
            else:
                try:
                    if self.recorded is not None and tool.needs in LIVE_NEEDS:
                        if call.key not in self.recorded:
                            raise ToolError("раунд закончился, живых данных нет")
                        text = self.recorded[call.key]
                    else:
                        text = await getattr(self, f"_{call.name}")(**call.args)
                    self._cache[call.key] = (text, True)
                    self.seen_text.append(text)
                except ToolError as e:
                    ok, text = False, f"{e}. Повтор с теми же аргументами даст то же самое"
                    self._cache[call.key] = (text, False)
                except (KidMeshError, TypeError, ValueError, AttributeError) as e:
                    log.warning("tool %s failed on %r: %s", call.name, call.args, e)
                    ok, text = False, "инструмент упал на этих аргументах, проверь их типы"
        self.audit.append(
            {"tool": call.name, "args": call.args, "ok": ok, "repeated": repeated, "size": len(text),
             "ms": round((time.monotonic() - started) * 1000), "result": text, "filter": self._filters.get(call.key)}
        )  # fmt: skip
        return Outcome(call, text, ok, repeated)

    def add_cards(self, cards: Sequence[Card]) -> list[str]:
        lines = []
        for card in cards:
            cite = next((c for c, known in self.cards.items() if known == card), None)
            if cite is None:
                cite = f"K{len(self.cards) + 1}"
                self.cards[cite] = card
            lines.append(card_line(card, cite))
        return lines

    async def _kb_search(self, query: str) -> str:
        hits = await asyncio.to_thread(self.kb.search, query[:200], limit=8)
        return cap(self.add_cards([h.card for h in hits]))

    async def _proto_get(self, id: str) -> str:
        def read() -> list[str]:
            lines = []
            for kind, proto_id in self.kb.find_protos(id.strip())[:3]:
                data = dict(self.kb.merged(kind, proto_id) or {})
                path = self.kb.protos[(kind, proto_id)][1]
                lines.append(f"{kind} {proto_id}: {self.kb.name(kind, proto_id)} [{path}]")
                components = data.pop("components", {})
                lines.append(compact({k: v for k, v in data.items() if k not in ("type", "id")}, 600))
                lines += [f"  {name}: {compact(value, 300)}" for name, value in components.items() if value]
            return lines or [f"прототипа {id!r} нет"]

        return cap(await asyncio.to_thread(read))

    async def _loc_search(self, text: str) -> str:
        found = await asyncio.to_thread(self.kb.loc_search, text)
        return cap([f"{key} [{path}] = {value}" for key, value, path in found])

    async def _recipe_for(self, item: str) -> str:
        return cap(await asyncio.to_thread(recipe_for, self.kb, item))

    async def _uplink_info(self, item: str) -> str:
        return cap(await asyncio.to_thread(uplink_info, self.kb, item))

    def _code_path(self, path: str) -> Path:
        root = self.source_dir.resolve()
        parts = Path(path).parts
        if Path(path).is_absolute() or ".." in parts or any(p.startswith(".") for p in parts):
            raise ToolError("путь вне исходников")
        full = (root / path).resolve()
        if not full.is_relative_to(root) or full.suffix not in CODE_SUFFIXES:
            raise ToolError("этот файл читать нельзя")
        if not full.is_file():
            raise ToolError("такого файла нет")
        return full

    async def _code_search(self, pattern: str, glob: str = "*.cs") -> str:
        if not re.fullmatch(r"[\w*.\-]{1,60}", glob) or not any(glob.endswith(s) for s in CODE_SUFFIXES):
            raise ToolError("glob должен быть вида *.cs, *.yml, *.ftl или *.xaml")
        if len(pattern) > 200:
            raise ToolError("шаблон слишком длинный")
        dirs = [d for d in CODE_DIRS if (self.source_dir / d).is_dir()]
        if rg := shutil.which("rg"):
            command = [rg, "--no-config", "-n", "--no-heading", "--color", "never", "-m", "5", "-g", glob, "-e", pattern, "--", *dirs]
        elif grep := shutil.which("grep"):
            command = [grep, "-rnEI", "-m", "5", f"--include={glob}", "-e", pattern, "--", *dirs]
        else:
            raise ToolError("поиск по коду недоступен")
        process = await asyncio.create_subprocess_exec(
            *command, cwd=self.source_dir, stdin=asyncio.subprocess.DEVNULL,
            stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.DEVNULL,
        )  # fmt: skip
        try:
            out, _ = await asyncio.wait_for(process.communicate(), 15)
        except TimeoutError:
            process.kill()
            await process.wait()
            raise ToolError("поиск не уложился в 15 с, сузь шаблон") from None
        lines = out.decode("utf-8", "replace").splitlines()
        return cap([line[:240] for line in lines[: MAX_HITS * 4]])

    async def _code_read(self, path: str, from_line: int | str = 1, to_line: int | str = 0) -> str:
        full = self._code_path(path)
        try:
            first = max(1, int(from_line))
            last = int(to_line) or first + MAX_CODE_LINES - 1
        except ValueError:
            raise ToolError("номера строк должны быть числами") from None
        if last < first:
            raise ToolError("to_line меньше from_line")
        last = min(last, first + MAX_CODE_LINES - 1)
        lines = full.read_text(encoding="utf-8-sig", errors="replace").splitlines()[first - 1 : last]
        return cap([f"{path}:{n} {line.rstrip()}" for n, line in enumerate(lines, first)], 8000)

    def _clock(self, at: datetime) -> str:
        if self.zero is None:
            return at.strftime("%H:%M:%S")
        total = max(0, int((at - self.zero).total_seconds()))
        return f"{total // 3600:02}:{total // 60 % 60:02}:{total % 60:02}"

    def _time(self, value: str) -> datetime:
        match = re.fullmatch(r"(\d{1,2}):(\d{2})(?::(\d{2}))?", value.strip())
        if match is None or self.zero is None:
            raise ToolError("время нужно в виде ЧЧ:ММ:СС от начала раунда")
        hours, minutes, seconds = (int(g or 0) for g in match.groups())
        return self.zero + timedelta(hours=hours, minutes=minutes, seconds=seconds)

    def _span(self, since: str, until: str) -> tuple[datetime | None, datetime | None]:
        start = self._time(since) if since else None
        end = self._time(until) if until else None
        if start is not None and end is not None and end - start > MAX_SPAN:
            raise ToolError("промежуток больше 30 минут, сузь его")
        return start, end

    async def _ahelp_episode(self, id: str) -> str:
        episode = self.conversation.episode(id.strip())
        if episode is None:
            raise ToolError(f"эпизода {id!r} нет")
        return cap(full_episode(episode, self._clock, safe).splitlines())

    async def _ahelp_past(self, query: str, days: int | str = 14) -> str:
        try:
            span = min(30, max(1, int(days)))
        except ValueError:
            span = 14
        terms = [stem(w) for w in words(query) if len(w) >= 4][:6]
        if not terms:
            raise ToolError("нужны слова от 4 букв")
        patterns = [f"%{t}%" for t in terms if "%" not in t and "_" not in t]
        rows = await self.game.ahelp_past(patterns, self.now() - timedelta(days=span), server_id=self.server_id)
        return cap([f'{r["sent_at"]:%d.%m} игрок: "{safe(r["question"], 160)}" / админ: "{safe(r["answer"], 200)}"' for r in rows])

    async def _round_info(self) -> str:
        r = self.roster
        minutes = int(r.duration_s // 60)
        lines = [f"Раунд #{r.round_number}, {r.run_level}, идёт {minutes // 60:02}:{minutes % 60:02}, режим {r.gamemode}, карта {r.map_name}, онлайн {r.player_count}"]
        if r.motd:
            lines.append(f"Сообщение дня: {safe(r.motd, 1000)}")
        return cap(lines)

    def _players(self, text: str) -> list[RosterPlayer]:
        wanted = text.strip().lower()
        if not wanted:
            raise ToolError("нужно имя")
        exact = [p for p in self.roster.players if wanted in (p.username.lower(), (p.character or "").lower())]
        if exact:
            return exact
        return [
            p for p in self.roster.players
            if wanted in p.username.lower() or wanted in (p.character or "").lower() or wanted in (p.job or "").lower()
        ][:8]  # fmt: skip

    def _player_line(self, p: RosterPlayer) -> str:
        line = f"{p.username}: {p.character or 'без персонажа'}, {p.job or 'без должности'}, {STATE_RU.get(p.state, p.state)}"
        line += f", антаг: {', '.join(p.antag) or 'нет'}" + (", staff" if p.is_admin else "")
        if p.objectives:
            line += "; цели: " + "; ".join(p.objectives)
        if p.briefing:
            line += "; памятка роли: " + safe(p.briefing, 300)
        return line

    async def _player_find(self, text: str) -> str:
        return cap([f"{p.username}: {p.character or 'без персонажа'}, {p.job or 'без должности'}" for p in self._players(text)])

    async def _player_info(self, player: str) -> str:
        found = self._players(player)
        if len(found) != 1:
            raise ToolError("нужен один игрок, подходят: " + (", ".join(p.username for p in found) or "никто"))
        lines = [self._player_line(found[0])]
        hours = (await self.game.playtime_hours([found[0].user_id])).get(found[0].user_id)
        if hours is not None:
            lines.append(f"наиграно {hours:.1f} ч")
        return cap(lines)

    async def _user(self, name: str) -> UUID:
        if self.roster is not None:
            found = self._players(name)
            if len(found) == 1:
                return found[0].user_id
        user = await self.game.user_in_rounds(name.strip(), [r for r in (self.round_id,) if r is not None])
        if user is None:
            raise ToolError(f"игрока {name!r} нет в этом раунде")
        return user

    def _log_lines(self, rows: Sequence[Mapping]) -> list[str]:
        lines = []
        for row in rows:
            if is_excluded(row):
                continue
            text = safe(clean_log_message(row["message"], row["json"], erp_text=self.erp_text), 300)
            self.log_lines[row["admin_log_id"]] = f"{self._clock(row['date'])} {text}"
            lines.append(f"[L{row['admin_log_id']}] {self._clock(row['date'])} {text}")
        return lines

    def _note_filter(self, name: str, args: Mapping[str, Any], users: Sequence[UUID], since: datetime | None, until: datetime | None) -> None:
        self._filters[Call(name, {k: v for k, v in args.items() if v}).key] = {
            "players": [str(u) for u in users],
            "since": since.isoformat() if since else None,
            "until": until.isoformat() if until else None,
        }

    async def _users(self, players: str) -> list[UUID]:
        return [await self._user(n) for n in players.split(",") if n.strip()][:6]

    async def _logs_investigate(self, question: str, players: str, since: str = "", until: str = "") -> str:
        users = await self._users(players)
        start, end = self._span(since, until)
        rows = await self.game.round_logs(
            self.round_id, since=start, until=end, player_ids=users or None, limit=MAX_LOG_ROWS, newest=start is None
        )
        known = dict(self.log_lines)
        tagged = await self.game.log_players(self.round_id, [r["admin_log_id"] for r in rows])
        wanted = frozenset(users)
        ranked = sorted(rows, key=lambda r: (_tier(r, tagged.get(r["admin_log_id"], ()), wanted, self.owner), -r["admin_log_id"]))
        kept, used = [], 0
        for row in ranked:
            line = self._log_lines([row])
            if not line:
                continue
            used += len(line[0]) + 1
            if used > MAX_DIGEST_CHARS or len(kept) >= MAX_DIGEST_LINES:
                break
            kept.append((row["admin_log_id"], line[0]))
        lines = [line for _, line in sorted(kept)]
        offered = set(re.findall(r"^\[L(\d+)\]", "\n".join(lines), re.M))
        self._note_filter("logs_investigate", {"question": question, "players": players, "since": since, "until": until}, users, start, end)
        if not lines:
            self.log_lines = known
            return "записей нет"
        text = await digest(self.llm, question[:300], lines)
        cited = set(re.findall(r"\bL(\d+)\b", text))
        if wrong := cited - offered:
            text += "\nЭти ссылки не из логов, не используй: " + ", ".join(f"L{n}" for n in sorted(wrong, key=int))
        self.log_lines = {**known, **{int(n): self.log_lines[int(n)] for n in cited & offered}}
        return cap(text.splitlines())

    async def _live(self, path: str, **params: Any) -> dict:
        data = await self.live.get(path, **params)
        if data is None:
            raise ToolError("игровой сервер не ответил или таких данных нет")
        return data

    async def _player_inventory(self, player: str) -> str:
        data = await self._live("inventory", user=await self._user(player))
        return cap([live_item(i) for i in data.get("Items") or ()] or ["пусто"])

    async def _player_health(self, player: str) -> str:
        data = await self._live("health", user=await self._user(player))
        return cap([f"{k}: {compact(v, 400)}" for k, v in data.items() if v not in (None, [], {}, "")])

    async def _entity_inspect(self, entity: str) -> str:
        number = re.sub(r"\D", "", entity)
        if not number:
            raise ToolError("нужен номер сущности")
        data = await self._live("entity", entity=number)
        lines = [f"{data.get('Name')} ({data.get('Prototype')}) [n{number}]: {data.get('Description') or ''}".strip()]
        lines += [f"  {name}: {compact(value, 400)}" for name, value in (data.get("Components") or {}).items()]
        return cap(lines)

    async def _nearby(self, player: str, radius: int | str = 7) -> str:
        try:
            tiles = min(15, max(1, int(radius)))
        except ValueError:
            tiles = 7
        data = await self._live("nearby", user=await self._user(player), radius=tiles)
        lines = [f"{p['Username'] or 'без игрока'}: {p['Name']}, {p['Distance']:.0f} м, {p['State']}" for p in data.get("Players") or ()]
        return cap([*lines, *(live_item(i) for i in data.get("Entities") or ())] or ["никого"])

    async def _logs_search(self, players: str = "", text: str = "", since: str = "", until: str = "", impact: str = "") -> str:
        users = await self._users(players)
        if not users and not text:
            raise ToolError("укажи игроков или текст")
        levels = {"low": LogImpact.Low, "medium": LogImpact.Medium, "high": LogImpact.High, "extreme": LogImpact.Extreme}
        if impact and impact.lower() not in levels:
            raise ToolError("impact: low, medium, high или extreme")
        start, end = self._span(since, until)
        rows = await self.game.round_logs(
            self.round_id, since=start, until=end, player_ids=users or None, text=text or None,
            min_impact=int(levels[impact.lower()]) if impact else None, limit=MAX_LOGS, newest=start is None,
        )  # fmt: skip
        self._note_filter("logs_search", {"players": players, "text": text, "since": since, "until": until, "impact": impact}, users, start, end)
        return cap(self._log_lines(rows))

    async def _death_chain(self, player: str) -> str:
        user = await self._user(player)
        changes = await self.game.round_logs(self.round_id, player_ids=[user], text="state", limit=200, newest=True)
        changes = sorted(
            (r for r in changes if re.search(r"from \w+ to (?:Critical|SoftCrit|Dead)\b", r["message"])), key=lambda r: r["admin_log_id"]
        )
        if changes:
            self._note_filter(
                "death_chain", {"player": player}, [user], changes[0]["date"] - timedelta(seconds=45), changes[-1]["date"] + timedelta(seconds=5)
            )
        lines: list[str] = []
        for row in reversed(changes[-4:]):
            before = await self.game.round_logs(
                self.round_id, since=row["date"] - timedelta(seconds=45), until=row["date"], player_ids=[user],
                min_impact=int(LogImpact.Medium), limit=60, newest=True,
            )  # fmt: skip
            tagged = await self.game.log_players(self.round_id, [r["admin_log_id"] for r in before])
            ranked = sorted(before, key=lambda r: (_tier(r, tagged.get(r["admin_log_id"], ()), frozenset((user,)), user), -r["admin_log_id"]))
            chain = {r["admin_log_id"]: r for r in [*ranked[:DEATH_LINES], row]}
            lines += self._log_lines([chain[k] for k in sorted(chain)])
            lines.append("")
        return cap(lines) if lines else "переходов в крит или смерть в логах нет"

    async def _chat_log(self, player: str, since: str = "", until: str = "") -> str:
        user = await self._user(player)
        start, end = self._span(since, until)
        rows = await self.game.round_logs(
            self.round_id, since=start, until=end, types=[int(LogType.Chat)], player_ids=[user], limit=MAX_LOGS, newest=start is None
        )
        self._note_filter("chat_log", {"player": player, "since": since, "until": until}, [user], start, end)
        return cap(self._log_lines(rows))

    async def _player_record(self, player: str) -> str:
        user = await self._user(player)
        return cap([safe(line, 400) for line in await build_history(self.game, [(user, player.strip())], scope_server_id=self.scope_server_id)])
