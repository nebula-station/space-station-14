from __future__ import annotations

from datetime import datetime, timedelta, timezone

from admin_assist.draftstats import outcome, render, table

NOW = datetime(2026, 11, 29, 22, 0, tzinfo=timezone.utc)
DRAFT = "Здравствуйте! Иммурин, Девирейт и Космоцилин лечат вирусы."


def row(kind="mechanics", sent=None, distance=None, ago=10):
    return {"kind": kind, "draft": DRAFT, "sent_text": sent, "distance": distance,
            "message_id": None if sent is None else 1, "inserted_at": NOW - timedelta(minutes=ago)}


def test_outcomes():
    assert outcome(row(sent=DRAFT, distance=0), NOW) == "как есть"
    assert outcome(row(sent=DRAFT[:-1], distance=4), NOW) == "как есть"
    assert outcome(row(sent="Иммурин и Девирейт.", distance=20), NOW) == "поправил"
    assert outcome(row(sent="не знаю", distance=55), NOW) == "переписал"
    assert outcome(row(), NOW) == "не отправил"
    assert outcome(row(ago=1), NOW) is None


def test_table_and_render():
    rows = [row(sent=DRAFT, distance=0), row(), row(kind="complaint", sent="щас гляну", distance=55)]
    counts = table(rows, NOW)
    assert counts["mechanics"]["как есть"] == 1 and counts["mechanics"]["не отправил"] == 1
    text = render(counts, 1)
    assert "mechanics" in text and "итого" in text and render({}, 7) == "Черновиков за 7 дн. нет"
