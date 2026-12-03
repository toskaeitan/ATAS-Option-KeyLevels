"""One ThetaData option family attached to the shared Terminal stream."""
from __future__ import annotations

import asyncio
from collections import deque
import threading
import time

import core
from paired_session import PairedOptionSession, QUOTE_LAG, SubscriptionLimit


class ThetaSession(PairedOptionSession):
    provider_name = "ThetaData"
    MAX_PENDING_EVENTS = 500_000

    def __init__(self, day, contracts, historical, stream):
        super().__init__("", day, contracts, historical, 1)
        self.stream = stream
        self._events = deque()
        self._inbox_lock = threading.Lock()
        self._transport_epoch = 0
        self._overflow = False

    def _handoff_ns(self, now):
        # Theta's minute quote history covers (start, end] on minute boundaries.
        return -(-now // core.MINUTE) * core.MINUTE

    def _enqueue(self, event):
        with self._inbox_lock:
            if len(self._events) < self.MAX_PENDING_EVENTS:
                self._events.append(event)
            else:
                self._overflow = True
                with self.lock:
                    self.connected, self.tainted = False, True

    def _drain_events(self):
        with self._inbox_lock:
            if self._overflow:
                raise RuntimeError("ThetaData 行情缓冲已满，重新同步")
            batch, self._events = self._events, deque()
        for event in batch:
            self._market(event)
        if batch:
            self.last_message = time.monotonic()

    def _cut_watermark(self, now, streaming):
        if streaming and now > self.close_ns + 20 * core.NS and self._previous_cut < self.close_ns:
            raise RuntimeError("ThetaData 收盘切点待补齐，切换历史数据")
        return super()._cut_watermark(now, streaming)

    async def _serve(self):
        self.loop, self.task = asyncio.get_running_loop(), asyncio.current_task()
        async with self.historical.client() as http:
            if time.time_ns() >= self.close_ns + QUOTE_LAG * core.NS:
                await self._cuts(http, [])
                return
            await self._stream_cuts(http)

    async def _stream_cuts(self, http):
        loop = asyncio.get_running_loop()
        statuses = asyncio.Queue()

        def status_changed(state, error):
            with self._inbox_lock:
                if state != "ready":
                    self._transport_epoch += 1
                    self._events.clear()
                    self._overflow = False
                    with self.lock:
                        self.connected, self.tainted, self.error = False, True, error
                epoch = self._transport_epoch
            try:
                loop.call_soon_threadsafe(statuses.put_nowait, (state, error, epoch))
            except RuntimeError:
                pass  # the owning loop has shut down

        with self._inbox_lock:
            self._events.clear()
            self._overflow = False
        subscription = self.stream.register(self.c["raw_symbol"], self._enqueue, status_changed)
        status = asyncio.create_task(statuses.get())
        cuts = None
        try:
            while True:
                tasks = (status,) if cuts is None else (status, cuts)
                done, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
                if cuts in done:
                    await cuts
                    cuts = None
                if status not in done:
                    continue
                state, error, epoch = status.result()
                status = asyncio.create_task(statuses.get())
                if cuts is not None:
                    cuts.cancel()
                    await asyncio.gather(cuts, return_exceptions=True)
                    cuts = None
                if state == "rejected":
                    raise SubscriptionLimit(error or "ThetaData 拒绝订阅")
                if state != "ready":
                    if time.time_ns() >= self.close_ns + QUOTE_LAG * core.NS:
                        break
                    continue
                with self._inbox_lock:
                    if epoch != self._transport_epoch:
                        continue
                    self._new_generation()
                    self._acked = 1
                    if self._overflow:
                        raise RuntimeError("ThetaData 行情缓冲已满，重新同步")
                ready = asyncio.Event()
                ready.set()
                cuts = asyncio.create_task(self._cuts(http, [ready]))
        finally:
            self.stream.unregister(subscription)
            pending = [task for task in (status, cuts) if task is not None]
            for task in pending:
                task.cancel()
            await asyncio.gather(*pending, return_exceptions=True)
        self._new_generation()
        await self._cuts(http, [])

    def reconnect(self, reason):
        with self.lock:
            if self.tainted or self.stopped:
                return
            self.connected, self.tainted, self.error = False, True, reason
        if time.time_ns() < self.close_ns + QUOTE_LAG * core.NS:
            self.stream.reconnect(reason)
        else:
            self._cancel()
