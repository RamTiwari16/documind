import asyncio
import contextlib
import logging
import signal

from app.config import Settings
from app.logging_config import configure_logging

logger = logging.getLogger(__name__)


async def run(stop: asyncio.Event) -> None:
    """Ingestion worker. The RabbitMQ consumer arrives in M2; until then it idles."""
    logger.info("ingestion worker started")
    await stop.wait()
    logger.info("ingestion worker stopped")


async def _serve() -> None:
    stop = asyncio.Event()
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM):
        with contextlib.suppress(NotImplementedError):  # Windows has no loop signal handlers
            loop.add_signal_handler(sig, stop.set)
    await run(stop)


def main() -> None:
    configure_logging(Settings().log_level)
    asyncio.run(_serve())


if __name__ == "__main__":
    main()
