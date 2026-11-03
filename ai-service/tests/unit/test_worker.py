import asyncio
import logging

import pytest

from app import worker
from tests.conftest import TEST_API_KEY


async def test_worker_keeps_running_until_asked_to_stop() -> None:
    stop = asyncio.Event()
    task = asyncio.create_task(worker.run(stop))

    await asyncio.sleep(0)
    assert not task.done()

    stop.set()
    await asyncio.wait_for(task, timeout=1)
    assert task.done()


async def test_serve_runs_the_worker_with_a_stop_event(monkeypatch: pytest.MonkeyPatch) -> None:
    received: list[asyncio.Event] = []

    async def fake_run(stop: asyncio.Event) -> None:
        received.append(stop)

    monkeypatch.setattr(worker, "run", fake_run)

    await worker._serve()

    assert len(received) == 1
    assert not received[0].is_set()


@pytest.mark.usefixtures("restore_logging")
def test_main_configures_logging_and_starts_the_event_loop(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", TEST_API_KEY)
    monkeypatch.setenv("LOG_LEVEL", "ERROR")
    started: list[bool] = []
    monkeypatch.setattr(worker, "_serve", lambda: started.append(True))
    monkeypatch.setattr(worker.asyncio, "run", lambda coroutine: None)

    worker.main()

    assert started == [True]
    assert logging.getLogger().level == logging.ERROR
