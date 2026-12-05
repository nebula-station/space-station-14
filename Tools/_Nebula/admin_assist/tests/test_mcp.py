from __future__ import annotations


import httpx
import pytest

from admin_assist.config import load_config
from admin_assist.db import own_pool
from admin_assist.mcp import Desk, build_app, run_beside

from .conftest import RW_DSN
from .test_ask import rank, staff
from .world import ADMIN, P, log, say

__all__ = ["staff"]
pytestmark = pytest.mark.db


@pytest.fixture
async def desk(world, world_game, staff):
    own = await own_pool(RW_DSN)
    http = httpx.AsyncClient()
    yield Desk(load_config({}), world_game, own, None, http, rules="1.1 Гриф")
    await http.aclose()
    await own.close()


async def caller(desk):
    return await desk.caller("Bearer " + await desk.tokens.add(ADMIN, "boss"))


async def test_tokens_follow_the_admins_flags(desk, world):
    token = await desk.tokens.add(ADMIN, "boss")
    assert (await desk.caller(f"Bearer {token}")).admin == ADMIN
    assert await desk.caller("Bearer wrong") is None and await desk.caller("") is None and await desk.caller(f"Basic {token}") is None
    await world.execute("UPDATE admin SET deadminned = true")
    assert await desk.caller(f"Bearer {token}") is None
    await world.execute("UPDATE admin SET deadminned = false")
    assert await desk.caller(f"Bearer {token}") is not None
    (row,) = await desk.tokens.list()
    assert await desk.tokens.revoke(row["token_id"]) and await desk.caller(f"Bearer {token}") is None
    assert token not in str(dict(await world.fetchrow("SELECT * FROM admin_assist.mcp_token")))


async def test_rank_flags_and_negative_flags(desk, world, world_game):
    await world.execute("INSERT INTO admin_rank (admin_rank_id, name) VALUES (1, 'mod')")
    await world.execute("INSERT INTO admin_rank_flag (flag, admin_rank_id) VALUES ('VIEWNOTES', 1)")
    await world.execute("UPDATE admin SET admin_rank_id = 1")
    await world.execute("UPDATE admin_flag SET negative = true WHERE flag = 'LOGS'")
    try:
        assert await world_game.admin_flags(ADMIN) == {"ADMINHELP", "VIEWNOTES"}
    finally:
        await world.execute("UPDATE admin SET admin_rank_id = NULL")
        await world.execute("DELETE FROM admin_rank")


async def test_calls_are_limited_and_audited(desk, world):
    who = await caller(desk)
    names = {t.name for t in await desk.tools(who)}
    assert {"logs_search", "rounds", "assist_stats"} <= names and not names & {"player_record", "ahelp_episode"}
    await log(world, 5, "petya ударил vasya", 0, [P])
    await say(world, P, "чем лечить вирус?", 0)
    assert await desk.call(who, "logs_search", {"text": "ударил", "round": 7}) == (True, (await desk.call(who, "logs_search", {"text": "ударил", "round": "7"}))[1])
    ok, text = await desk.call(who, "logs_search", {"text": "ударил", "round": 7})
    assert ok and "[L5]" in text
    assert (await desk.call(who, "player_record", {"player": "vasya"}))[0] is False
    assert (await desk.call(who, "rounds", {"evil": 1}))[0] is False
    assert (await desk.call(who, "nope", {}))[0] is False
    assert (await desk.call(who, "round_summary", {"round": "x"}))[0] is False
    for name, args in (("rounds", {}), ("round_summary", {"round": 7}), ("ahelp_search", {"query": "вирус", "days": 30}), ("assist_stats", {}), ("bug_reports", {})):
        assert (await desk.call(who, name, args))[0], name
    audit = await world.fetch("SELECT tool, ok FROM admin_assist.mcp_call ORDER BY call_id")
    assert len(audit) == 12 and audit[0]["tool"] == "logs_search" and not audit[3]["ok"]


async def test_other_servers_rounds_are_closed(desk):
    who = await caller(desk)
    desk.server_id = 2
    assert (await desk.call(who, "logs_search", {"text": "x", "round": 7}))[1] == "такого раунда на этом сервере нет"
    assert (await desk.call(who, "round_summary", {"round": 7}))[0] is False


async def test_over_http(desk, world):
    app, guarded = build_app(desk)
    token = await desk.tokens.add(ADMIN, "boss")
    headers = {"Accept": "application/json, text/event-stream", "Authorization": f"Bearer {token}"}

    async def rpc(client, method, params, **extra):
        body = {"jsonrpc": "2.0", "id": 1, "method": method, "params": params}
        return await client.post("/mcp", json=body, headers={**headers, **extra})

    async with app.router.lifespan_context(app):
        transport = httpx.ASGITransport(app=guarded)
        async with httpx.AsyncClient(transport=transport, base_url="http://127.0.0.1:8765") as client:
            denied = await rpc(client, "tools/list", {}, Authorization="Bearer wrong")
            assert denied.status_code == 401
            hello = {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "t", "version": "1"}}
            assert (await rpc(client, "initialize", hello)).status_code == 200
            listed = (await rpc(client, "tools/list", {})).json()["result"]["tools"]
            assert "rounds" in {t["name"] for t in listed}
            search = next(t for t in listed if t["name"] == "logs_search")
            assert "round" in search["inputSchema"]["properties"]
            await rank(world, "ADMINHELP")
            listed = (await rpc(client, "tools/list", {})).json()["result"]["tools"]
            assert "logs_search" not in {t["name"] for t in listed}
            result = (await rpc(client, "tools/call", {"name": "rounds", "arguments": {}})).json()["result"]
            assert not result["isError"] and "раунд #3" in result["content"][0]["text"]
            assert all(t["annotations"]["readOnlyHint"] for t in listed)

            resources = (await rpc(client, "resources/list", {})).json()["result"]["resources"]
            assert {"assist://rules", "assist://notes"} <= {r["uri"] for r in resources}
            for resource in resources:
                read = (await rpc(client, "resources/read", {"uri": resource["uri"]})).json()["result"]["contents"][0]
                assert read["text"]
            assert "error" in (await rpc(client, "resources/read", {"uri": "assist://../config.toml"})).json()

            prompts = (await rpc(client, "prompts/list", {})).json()["result"]["prompts"]
            assert {p["name"] for p in prompts} == {"investigate", "triage_bug", "appeal", "round_report"}
            got = (await rpc(client, "prompts/get", {"name": "appeal", "arguments": {"player": "vasya", "round": "{player}"}})).json()["result"]
            assert "игрок vasya, раунд id {player}" in got["messages"][0]["content"]["text"]
            assert "error" in (await rpc(client, "prompts/get", {"name": "appeal", "arguments": {}})).json()
    logged = {r["tool"] for r in await world.fetch("SELECT tool FROM admin_assist.mcp_call")}
    assert {"rounds", "resource", "prompt:appeal"} <= logged


async def test_it_listens_beside_the_sidecar_and_stops_with_it(desk):
    import asyncio
    import socket

    with socket.socket() as free:
        free.bind(("127.0.0.1", 0))
        port = free.getsockname()[1]
    await run_beside(desk, port)
    desk.server_id = 1
    token = await desk.tokens.add(ADMIN, "boss")
    task = asyncio.ensure_future(run_beside(desk, port))
    headers = {"Accept": "application/json, text/event-stream", "Authorization": f"Bearer {token}"}
    async with httpx.AsyncClient() as client:
        for _ in range(50):
            try:
                answer = await client.post(f"http://127.0.0.1:{port}/mcp", json={"jsonrpc": "2.0", "id": 1, "method": "tools/list", "params": {}}, headers=headers)
                break
            except httpx.TransportError:
                await asyncio.sleep(0.1)
        assert answer.status_code == 200 and answer.json()["result"]["tools"]
        evil = await client.post(f"http://127.0.0.1:{port}/mcp", json={}, headers={**headers, "Host": "evil.example"})
        assert evil.status_code >= 400
    with socket.socket() as busy:
        busy.bind(("127.0.0.1", 0))
        busy.listen()
        await asyncio.wait_for(run_beside(desk, busy.getsockname()[1]), 5)
    task.cancel()
    await asyncio.wait_for(asyncio.gather(task, return_exceptions=True), 8)
    async with httpx.AsyncClient() as client:
        with pytest.raises(httpx.TransportError):
            await client.get(f"http://127.0.0.1:{port}/mcp", timeout=2)


