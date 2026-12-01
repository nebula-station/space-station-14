from __future__ import annotations

from admin_assist.kidmesh import KidMeshError
from admin_assist.tips import choose

from .fakes import FakeLLM


async def test_choose_reads_one_word_and_ignores_the_rest():
    assert await choose(FakeLLM(tips="Mechanics."), ["как сделать алтарь технологий?"]) == "mechanics"
    assert await choose(FakeLLM(tips="none"), ["спасибо"]) is None
    assert await choose(FakeLLM(tips="ban him"), ["он гриферит"]) is None
    assert await choose(FakeLLM(tips=KidMeshError("down")), ["что за правило 2.2"]) is None
    assert await choose(FakeLLM(), ["", "  "]) is None


async def test_choose_sends_only_the_last_three_messages():
    llm = FakeLLM(tips="bug")
    await choose(llm, ["1", "2", "3", "4"])
    prompt = llm.calls[-1][1]
    assert "- 2\n- 3\n- 4" in prompt and "- 1\n" not in prompt
