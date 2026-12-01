from __future__ import annotations

import argparse
import asyncio
import logging
from datetime import datetime, timedelta, timezone

import httpx

from . import conversation, proposals
from .__main__ import open_knowledge, read_rules
from .config import load_config, read_cvars
from .db import GameDb, own_pool
from .delivery import LogDelivery
from .kidmesh import KidMesh
from .ledger import PgLedger
from .proposals import QUEUED
from .service import Service
from .store import Store


async def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(prog="admin_assist.bootstrap", description="Draft knowledge base proposals from past A-Help.")
    parser.add_argument("--config", required=True, help="the game server's TOML config with the admin_assist.* cvars")
    parser.add_argument("--days", type=int, default=14)
    args = parser.parse_args(argv)
    logging.basicConfig(level=logging.WARNING, format="%(message)s")

    config = load_config(read_cvars(args.config))
    rules = read_rules(config)
    game = await GameDb.connect(config.game_dsn, config.db_statement_timeout_ms)
    own = await own_pool(config.own_dsn, config.db_statement_timeout_ms)
    http = httpx.AsyncClient(timeout=config.kidmesh_timeout_s)
    llm = KidMesh(config, PgLedger(own), http=http)
    try:
        service = Service(config, game, Store(own), llm, LogDelivery(), http, rules=rules)
        kb = await asyncio.to_thread(open_knowledge, config, rules)
        if kb is not None:
            await service.set_knowledge(kb)
        now = datetime.now(timezone.utc)
        server_id = await game.server_id(config.server_name) if config.server_name else None
        made = seen = 0
        for channel in await game.ahelp_channels(now - timedelta(days=args.days), server_id=server_id):
            owner, round_id = channel["ticket_owner_user_id"], channel["round_id"]
            rows = await game.ahelp_messages(owner, round_id)
            built = conversation.build(owner, round_id, rows)
            for episode in proposals.finished(built, now, timedelta(minutes=2)):
                seen += 1
                found = await service.propose(episode, owner, round_id, rows[-1]["server_id"], state=QUEUED)
                if found is not None and found.kind != proposals.NONE:
                    made += 1
                    print(f"{found.kind}: {found.question} = {found.answer}")
        print(f"\n{made} proposals from {seen} episodes")
    finally:
        await http.aclose()
        await own.close()
        await game.close()


if __name__ == "__main__":
    asyncio.run(main())
