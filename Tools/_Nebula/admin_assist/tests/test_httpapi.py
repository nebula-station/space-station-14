from __future__ import annotations

import httpx
import pytest

from admin_assist.httpapi import HttpApi

from .fakes import FakeLLM


@pytest.fixture
async def api():
    clock = [100.0]
    server = HttpApi(FakeLLM(proofread="Ответ: нет", tips=lambda prompt: "Mechanics." if "лечат" in prompt else "none"), "secret", clock=lambda: clock[0])
    server.now = clock
    await server.start(0)
    yield server
    await server.close()


async def post(api, *, token="secret", path="/proofread", **body):
    async with httpx.AsyncClient() as client:
        return await client.post(f"http://127.0.0.1:{api.port}{path}", json=body, headers={"Authorization": f"SS14Token {token}"})


async def test_proofread_over_http(api):
    response = await post(api, admin="a", text="Ответ - нет")
    assert response.status_code == 200 and response.json()["text"] == "Ответ: нет"
    assert (await post(api, admin="a", text="ещё")).status_code == 429
    assert (await post(api, admin="b", text="ещё")).status_code == 200
    api.now[0] += 2
    assert (await post(api, admin="a", text="ещё")).status_code == 200


async def test_bad_requests(api):
    assert (await post(api, token="wrong", admin="a", text="x")).status_code == 401
    assert (await post(api, path="/other", admin="a", text="x")).status_code == 404
    assert (await post(api, admin="a", text="  ")).status_code == 400
    assert (await post(api, admin="a", text="я" * 20_000)).status_code == 400
    assert (await post(api, admin="c", text="Ответ нет")).status_code == 200


async def test_tip_over_http(api):
    assert (await post(api, path="/tip", texts=["есть лекарства которые лечат вирусы?"])).json() == {"tip": "mechanics"}
    assert (await post(api, path="/tip", texts=["спасибо"])).json() == {"tip": None}
    assert (await post(api, path="/tip", texts="не список")).status_code == 400
