from __future__ import annotations

import asyncio
from dataclasses import dataclass, field
from datetime import datetime
from uuid import UUID

QUEUED, WAITING, GENERATING, DONE, EMPTY, FAILED, TRIAGED = (
    "queued", "waiting_typing", "generating", "done", "empty", "failed", "triaged",
)  # fmt: skip
MANUAL, FOLLOWUP, AUTO = "manual", "followup", "auto"

NOTHING = "Нечего разбирать: игрок не писал в этом раунде"
ONLY_STAFF = "Нечего разбирать: в канале только сообщения админов"
NO_MODEL = "Ошибка: модель не ответила"
BROKEN = "Ошибка разбора, подробности в логе сайдкара"
RESTARTED = "Сайдкар перезапускался"
STOPPED = "Остановлено"


@dataclass
class Job:
    job_id: int | None
    owner: UUID
    round_id: int | None
    server_id: int | None
    trigger: str
    requested_at: datetime
    request_id: int | None = None
    player_typing: bool = False
    seen_through: int = 0
    stopped: bool = False
    hints: list[str] = field(default_factory=list)
    task: asyncio.Task | None = None
    state: str = QUEUED
