from __future__ import annotations

from dataclasses import replace

import httpx
import pytest

from admin_assist.live import LiveApi
from admin_assist.roster import RosterPlayer, RoundState
from admin_assist.tools import Call

from .test_agent import P, kb, toolbox

__all__ = ["kb"]


class Server:
    def __init__(self) -> None:
        self.requests: list[httpx.Request] = []
        self.answers = {
            "inventory": {"Items": [{"Slot": "holster", "Name": "револьвер", "Prototype": "WeaponRevolver", "Entity": 42}]},
            "health": {"Damage": {"Blunt": 10}, "Diseases": ["грипп"], "Bleed": 0, "Temperature": None},
            "entity": {"Name": "ядро", "Prototype": "AnomalyCore", "Description": "инертное", "Components": {"AnomalyCore": {"IsDecayed": True}}},
            "nearby": {"Players": [{"Username": "petya", "Name": "Пётр", "Distance": 2.0, "State": "alive"}], "Entities": []},
        }

    def __call__(self, request: httpx.Request) -> httpx.Response:
        self.requests.append(request)
        answer = self.answers.get(request.url.path.rsplit("/", 1)[1])
        return httpx.Response(200, json=answer) if answer is not None else httpx.Response(404)


@pytest.fixture
def server():
    return Server()


@pytest.fixture
def live(config, server):
    clock = [0.0]
    cfg = replace(config, round_state_url="http://127.0.0.1:1212/admin_assist/round_state", round_state_token="secret")
    api = LiveApi(cfg, httpx.AsyncClient(transport=httpx.MockTransport(server)), clock=lambda: clock[0])
    api.now = clock
    return api


def box_with(kb, live, kind):
    box = toolbox(kb, kind)
    box.live = live
    box.roster = RoundState("nebula", 7, 3, "InRound", 60.0, "traitor", "Box", 1, (RosterPlayer(P, "vasya", "Вася", "инженер", (), "alive", False),))
    return box


async def test_live_tools_read_the_game_server(kb, live, server):
    box = box_with(kb, live, "bug")
    result = await box.run(Call("player_inventory", {"player": "vasya"}))
    assert result.text == "holster: револьвер (WeaponRevolver) [n42]"
    request = server.requests[0]
    assert request.method == "GET" and request.url.path == "/admin_assist/live/inventory" and request.url.params["user"] == str(P)
    assert request.headers["authorization"] == "SS14Token secret"
    assert "IsDecayed" in (await box.run(Call("entity_inspect", {"entity": "n42"}))).text
    health = (await box.run(Call("player_health", {"player": "vasya"}))).text
    assert "грипп" in health and "Temperature" not in health
    assert not (await box.run(Call("nearby", {"player": "vasya"}))).ok
    nearby = await box_with(kb, live, "complaint").run(Call("nearby", {"player": "vasya", "radius": 99}))
    assert "petya" in nearby.text and server.requests[-1].url.params["radius"] == "15"


async def test_live_answers_are_cached_for_a_minute(live, server):
    await live.get("health", user=P)
    await live.get("health", user=P)
    assert len(server.requests) == 1
    live.now[0] += 61
    await live.get("health", user=P)
    assert len(server.requests) == 2


async def test_a_dead_game_server_is_a_tool_error(kb, live, server):
    server.answers.clear()
    result = await box_with(kb, live, "bug").run(Call("player_inventory", {"player": "vasya"}))
    assert not result.ok and "не ответил" in result.text


async def test_recorded_rounds_replay_live_results(kb):
    box = toolbox(kb, "bug")
    call = Call("player_inventory", {"player": "vasya"})
    box.recorded = {call.key: "holster: револьвер"}
    assert (await box.run(call)).text == "holster: револьвер"
    missing = await box.run(Call("player_health", {"player": "vasya"}))
    assert not missing.ok and "раунд закончился" in missing.text


def test_flags_decide_what_an_admin_may_use(kb, live):
    box = box_with(kb, live, "ask")
    box.flags = frozenset({"ADMINHELP"})
    names = {t.name for t in box.available()}
    assert "kb_search" in names and "player_inventory" in names and not names & {"logs_search", "player_record", "logs_investigate"}
    box.flags = frozenset({"ADMINHELP", "LOGS", "VIEWNOTES"})
    assert {"logs_search", "player_record"} <= {t.name for t in box.available()}
    box.flags = frozenset()
    assert box.available() == []
