from __future__ import annotations

import argparse
import asyncio
import logging
import os
import signal
import sys
import threading
from collections.abc import Callable
from pathlib import Path
from typing import TYPE_CHECKING, BinaryIO

import httpx

from .config import Config, ConfigError, load_config, read_cvars, read_stdin_cvars
from .context import record_scope
from .db import GameDb, own_pool
from .delivery import LogDelivery
from .httpapi import HttpApi
from .kidmesh import KidMesh
from .knowledge import Knowledge
from .ledger import PgLedger
from .live import LiveApi
from .modelwatch import ModelWatch
from .notes import read_notes, read_playbooks
from .pipeline import Pipeline
from .service import Service
from .store import Store

if TYPE_CHECKING:
    from .mcp import Desk

log = logging.getLogger("admin_assist")


def read_rules(config: Config) -> str:
    if not config.rules_file:
        raise ConfigError("admin_assist.rules_file is not set: the summary prompt needs the server rules")
    path = Path(config.rules_file)
    try:
        rules = path.read_text(encoding="utf-8").strip()
    except OSError as e:
        raise ConfigError(f"admin_assist.rules_file={config.rules_file!r} cannot be read: {e}") from None
    if not rules:
        raise ConfigError(f"admin_assist.rules_file={config.rules_file!r} is empty")
    return rules


ROOT = Path(__file__).resolve().parent.parent
REPO = [ROOT, *ROOT.parents][:4][-1]
GUIDE_DIR = ROOT / "resources" / "ServerInfo"
CACHE_FILE = ROOT / ".cache" / "knowledge.sqlite"


def resources_dir(config: Config) -> Path | None:
    candidates = [Path(config.resources_dir)] if config.resources_dir else [ROOT.parent / "Resources", REPO / "Resources"]
    return next((c for c in candidates if (c / "Prototypes").is_dir()), None)


def source_dir(config: Config) -> Path | None:
    candidate = Path(config.source_dir) if config.source_dir else REPO
    return candidate if (candidate / "Content.Server").is_dir() else None


def open_knowledge(config: Config, rules: str) -> Knowledge | None:
    resources = resources_dir(config)
    if resources is None:
        log.warning("no game Resources found (admin_assist.resources_dir): questions are answered without the knowledge index")
        return None
    return Knowledge.open(resources, rules, CACHE_FILE, guide=GUIDE_DIR if GUIDE_DIR.is_dir() else None)


async def build_knowledge(config: Config, rules: str, service: Service, desk: Desk | None = None) -> None:
    try:
        kb = await asyncio.to_thread(open_knowledge, config, rules)
    except Exception:
        log.exception("the knowledge index could not be built: questions are answered without it")
        return
    if kb is not None:
        await service.set_knowledge(kb)
        if desk is not None:
            desk.kb = kb


def check(config: Config) -> None:
    for name, value in (("admin_assist.game_dsn", config.game_dsn), ("admin_assist.own_dsn", config.own_dsn)):
        if not value:
            raise ConfigError(f"{name} is not set")
    if not config.models["main"].api_key:
        raise ConfigError("no KIDMesh key: set admin_assist.kidmesh_key (or admin_assist.model_main_key)")


def watch_stdin(stream: BinaryIO, loop: asyncio.AbstractEventLoop, stop: Callable[[], object]) -> threading.Thread:
    fd = stream.fileno()

    def wait() -> None:
        while os.read(fd, 65536):
            pass
        log.info("the game server closed stdin")
        loop.call_soon_threadsafe(stop)

    thread = threading.Thread(target=wait, name="stdin-watch", daemon=True)
    thread.start()
    return thread


async def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(prog="admin_assist", description="Nebula Admin Assist sidecar.")
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--config", help="the game server's TOML config with the admin_assist.* cvars")
    source.add_argument(
        "--config-stdin",
        action="store_true",
        help="read the config from stdin as sent by the game server (length line, then TOML) and stop once stdin closes",
    )
    args = parser.parse_args(argv)

    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s: %(message)s")
    logging.getLogger("httpx").setLevel(logging.WARNING)
    cvars = read_stdin_cvars(sys.stdin.buffer) if args.config_stdin else read_cvars(args.config)
    config = load_config(cvars)
    check(config)
    rules = read_rules(config)

    game = await GameDb.connect(config.game_dsn, config.db_statement_timeout_ms)
    own = await own_pool(config.own_dsn, config.db_statement_timeout_ms)
    http = httpx.AsyncClient(timeout=config.kidmesh_timeout_s)
    api: HttpApi | None = None
    knowledge: asyncio.Future | None = None
    mcp: asyncio.Future | None = None
    try:
        delivery = LogDelivery()
        llm = KidMesh(config, PgLedger(own), http=http, alert=delivery.alert)
        watch = ModelWatch(config, http, llm, delivery.alert)
        store = Store(own)
        if problem := await store.check_schema():
            raise ConfigError(problem)
        live = LiveApi(config, http)
        pipeline = Pipeline(
            config, game, llm, rules=rules, notes=read_notes(), playbooks=read_playbooks(), source_dir=source_dir(config),
            live=live,
        )
        service = Service(config, game, store, llm, delivery, http, rules=rules, watch=watch, pipeline=pipeline)
        desk = None
        if config.mcp_port:
            from .mcp import Desk, run_beside

            desk = Desk(config, game, own, llm, http, source=source_dir(config), live=live, rules=rules)
            desk.server_id = await game.server_id(config.server_name) if config.server_name else None
            desk.scope = await record_scope(game, config)
            mcp = asyncio.ensure_future(run_beside(desk, config.mcp_port))
        knowledge = asyncio.ensure_future(build_knowledge(config, rules, service, desk))
        if config.http_token:
            api = HttpApi(llm, config.http_token)
            try:
                await api.start(config.http_port)
            except OSError as e:
                log.warning("http: cannot listen on port %s, proofreading is off: %s", config.http_port, e)

        running = asyncio.ensure_future(service.run())
        loop = asyncio.get_running_loop()
        for sig in (signal.SIGINT, signal.SIGTERM):
            try:
                loop.add_signal_handler(sig, running.cancel)
            except NotImplementedError:
                pass
        if args.config_stdin:
            watch_stdin(sys.stdin.buffer, loop, running.cancel)
        try:
            await running
        except asyncio.CancelledError:
            log.info("stopping")
    finally:
        if knowledge is not None:
            knowledge.cancel()
        if mcp is not None:
            mcp.cancel()
            await asyncio.gather(mcp, return_exceptions=True)
        if api is not None:
            await api.close()
        await http.aclose()
        await own.close()
        await game.close()


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except ConfigError as e:
        raise SystemExit(f"admin_assist: {e}") from None
