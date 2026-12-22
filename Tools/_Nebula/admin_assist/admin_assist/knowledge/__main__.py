from __future__ import annotations

import argparse
import logging

from ..__main__ import CACHE_FILE, open_knowledge, read_rules
from ..config import load_config, read_cvars


def main() -> None:
    parser = argparse.ArgumentParser(prog="admin_assist.knowledge", description="Build or query the knowledge index.")
    parser.add_argument("action", choices=("build", "search"))
    parser.add_argument("query", nargs="*")
    parser.add_argument("--config", required=True, help="the game server's TOML config with the admin_assist.* cvars")
    args = parser.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(message)s")
    config = load_config(read_cvars(args.config))
    kb = open_knowledge(config, read_rules(config))
    if kb is None:
        raise SystemExit(1)
    if args.action == "build":
        print(CACHE_FILE)
        return
    for hit in kb.search(" ".join(args.query)):
        print(f"{hit.score:.2f} {hit.card.source}:{hit.card.key} | {hit.card.title} | {hit.card.text[:120]!r}")


if __name__ == "__main__":
    main()
