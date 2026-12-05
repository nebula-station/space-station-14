from __future__ import annotations

import argparse
import asyncio
from collections import Counter, defaultdict
from collections.abc import Iterable, Mapping
from datetime import datetime, timedelta, timezone

from .config import load_config, read_cvars
from .db import own_pool

UNUSED_AFTER = timedelta(minutes=5)
OUTCOMES = ("как есть", "поправил", "переписал", "не отправил")


def outcome(row: Mapping, now: datetime) -> str | None:
    if row["message_id"] is None:
        return "не отправил" if now - row["inserted_at"] >= UNUSED_AFTER else None
    draft, sent = row["draft"] or "", row["sent_text"] or ""
    distance = row["distance"] or 0
    if distance <= max(3, len(draft) // 10):
        return "как есть"
    if distance * 2 <= max(len(draft), len(sent)):
        return "поправил"
    return "переписал"


def table(rows: Iterable[Mapping], now: datetime) -> dict[str, Counter]:
    out: dict[str, Counter] = defaultdict(Counter)
    for row in rows:
        if (o := outcome(row, now)) is not None:
            out[row["kind"] or "?"][o] += 1
    return out


def render(counts: Mapping[str, Counter], days: float) -> str:
    if not counts:
        return f"Черновиков за {days:g} дн. нет"
    head = f"{'вид':12}" + "".join(f"{o:>13}" for o in OUTCOMES) + f"{'всего':>8}"
    lines = [f"Черновики за {days:g} дн.", head]
    total: Counter = Counter()
    for kind in sorted(counts, key=lambda k: -sum(counts[k].values())):
        c = counts[kind]
        total.update(c)
        n = sum(c.values())
        lines.append(f"{kind:12}" + "".join(f"{c[o]:>7} {100 * c[o] // n:>3}%" for o in OUTCOMES) + f"{n:>8}")
    n = sum(total.values())
    lines.append(f"{'итого':12}" + "".join(f"{total[o]:>7} {100 * total[o] // n:>3}%" for o in OUTCOMES) + f"{n:>8}")
    return "\n".join(lines)


async def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="admin_assist.draftstats", description="How admins used the drafts, by ticket kind.")
    parser.add_argument("--config", required=True, help="the game server config with admin_assist.own_dsn")
    parser.add_argument("--days", type=float, default=1.0)
    args = parser.parse_args(argv)
    config = load_config(read_cvars(args.config))
    pool = await own_pool(config.own_dsn, config.db_statement_timeout_ms)
    now = datetime.now(timezone.utc)
    try:
        async with pool.acquire() as conn, conn.transaction(readonly=True):
            rows = await conn.fetch(
                """
                SELECT s.fields->>'kind' AS kind, d.draft, d.sent_text, d.distance, d.message_id, d.inserted_at
                FROM admin_assist.draft_use d JOIN admin_assist.ahelp_summary s ON s.summary_id = d.summary_id
                WHERE d.inserted_at >= $1
                """,
                now - timedelta(days=args.days),
            )
    finally:
        await pool.close()
    print(render(table(rows, now), args.days))
    return 0


if __name__ == "__main__":
    raise SystemExit(asyncio.run(main()))
