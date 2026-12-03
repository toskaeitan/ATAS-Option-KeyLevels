"""One Theta Terminal v3 WebSocket shared by the ES and NQ engine threads."""
from __future__ import annotations

import asyncio
from collections.abc import Callable, Iterable
from contextlib import AsyncExitStack
from dataclasses import dataclass, field
from datetime import datetime, timedelta
from itertools import count, islice
import json
import logging
import math
import threading
from zoneinfo import ZoneInfo

from aiohttp import ClientError, ClientSession, ClientTimeout, ClientWSTimeout, TraceConfig
from aiohttp import WSServerHandshakeError, WSMsgType

from theta_history import validate_origin

log = logging.getLogger(__name__)
Symbol = tuple[str, int, int, str]
Channel = tuple[Symbol, str]
NY = ZoneInfo("America/New_York")
ACK_TIMEOUT = 25
REQUEST_WINDOW = 128
REJECTIONS = {"MAX_STREAMS_REACHED", "INVALID_PERMS"}


class _Retry(RuntimeError):
    pass


class _Rejected(RuntimeError):
    pass


@dataclass(eq=False)
class _Subscription:
    channels: frozenset[Channel]
    on_message: Callable[[dict], None]
    on_status: Callable[[str, str | None], None]
    cancelled: threading.Event = field(default_factory=threading.Event)

    def message(self, event):
        if not self.cancelled.is_set():
            _notify(self.on_message, event)

    def status(self, state, error=None):
        if not self.cancelled.is_set():
            _notify(self.on_status, state, error)


def _notify(callback, *args):
    try:
        callback(*args)
    except Exception:
        log.exception("Theta stream callback failed")


def _market_message(symbol, kind, payload):
    day = str(payload["date"])
    ms = int(payload["ms_of_day"])
    if not 0 <= ms < 86_400_000:
        raise ValueError("invalid millisecond of day")
    local = datetime(int(day[:4]), int(day[4:6]), int(day[6:]), tzinfo=NY)
    timestamp = int((local + timedelta(milliseconds=ms)).timestamp()) * 1000 + ms % 1000
    if kind == "QUOTE":
        bid, ask = float(payload["bid"]), float(payload["ask"])
        if not (math.isfinite(bid) and math.isfinite(ask)):
            raise ValueError("invalid quote price")
        return {"ev": "Q", "sym": symbol, "t": timestamp, "bp": bid, "ap": ask}
    price, size = float(payload["price"]), int(payload["size"])
    if not math.isfinite(price):
        raise ValueError("invalid trade price")
    return {"ev": "T", "sym": symbol, "t": timestamp, "p": price, "s": size}


class _Connection:
    """Request and acknowledgement state for one socket generation."""

    def __init__(self, stream, ws):
        self.stream, self.ws = stream, ws
        self.accepted: set[Channel] = set()
        self.pending: dict[int, tuple[Channel, float]] = {}
        self.in_flight: dict[Channel, int] = {}
        self.waiting = {sub: set(sub.channels) for sub in stream._subscriptions}
        self.connected = False
        self.connect_deadline = asyncio.get_running_loop().time() + ACK_TIMEOUT

    def add(self, sub):
        self.waiting[sub] = set(sub.channels) - self.accepted
        self._publish_ready()

    def _publish_ready(self):
        if self.connected:
            for sub, remaining in tuple(self.waiting.items()):
                if not remaining:
                    del self.waiting[sub]
                    self.stream._retry_delay = 0.5
                    sub.status("ready")

    def _acknowledge(self, header):
        try:
            request_id = int(header["req_id"])
        except (KeyError, ValueError, TypeError):
            raise _Retry("Theta Terminal 订阅回执缺少有效的请求 ID") from None
        pending = self.pending.pop(request_id, None)
        if pending is None:
            return
        channel, _ = pending
        del self.in_flight[channel]
        response = header.get("response")
        if response == "SUBSCRIBED":
            self.accepted.add(channel)
            for sub in self.stream._channels.get(channel, ()):
                if sub in self.waiting:
                    self.waiting[sub].discard(channel)
        elif response in REJECTIONS:
            for sub in tuple(self.stream._channels.get(channel, ())):
                self.stream._reject(sub, f"Theta Terminal 订阅失败 ({response})")
        else:
            raise _Retry("Theta Terminal 返回了订阅错误")
        self.stream._changed.set()

    async def read(self):
        while True:
            # Terminal sends an application heartbeat once a second. WebSocket PONGs
            # alone do not establish that the Terminal is delivering data or status.
            async with asyncio.timeout(15):
                frame = await self.ws.receive()
            if frame.type in (WSMsgType.CLOSE, WSMsgType.CLOSING, WSMsgType.CLOSED, WSMsgType.ERROR):
                break
            try:
                data = json.loads(frame.data)
                header = data["header"]
                kind, status = header["type"], header["status"]
                if self.connected and status in {"DISCONNECTED", "CONNECTING", "RECONNECTING"}:
                    raise _Retry("Theta Terminal 与行情上游的连接中断")
                if not self.connected and status == "CONNECTED":
                    self.connected = True
                    self.stream._changed.set()
                if kind == "REQ_RESPONSE":
                    self._acknowledge(header)
                elif status == "CONNECTED" and kind in ("QUOTE", "TRADE"):
                    contract = data["contract"]
                    if contract["security_type"] == "OPTION":
                        symbol = (contract["root"], int(contract["expiration"]),
                                  int(contract["strike"]), contract["right"])
                        subscribers = self.stream._channels.get((symbol, kind))
                        if subscribers:
                            message = _market_message(symbol, kind, data[kind.lower()])
                            for sub in subscribers:
                                sub.message(message)
                self._publish_ready()
            except (KeyError, TypeError, ValueError, OverflowError):
                raise _Retry("Theta Terminal 发送了无法解析的流消息") from None
        raise _Retry("Theta Terminal WebSocket 已断开")

    async def _request(self, channel, add):
        symbol, kind = channel
        root, expiry, strike, right = symbol
        request_id = next(self.stream._ids)
        if add:
            deadline = asyncio.get_running_loop().time() + ACK_TIMEOUT
            self.pending[request_id] = channel, deadline
            self.in_flight[channel] = request_id
            self.stream._claimed.add(channel)
        async with asyncio.timeout(5):
            await self.ws.send_json({
                "msg_type": "STREAM", "sec_type": "OPTION", "req_type": kind,
                "add": add, "id": request_id,
                "contract": {"root": root, "expiration": expiry, "strike": strike, "right": right},
            })

    async def write(self):
        stream = self.stream
        while True:
            stream._changed.clear()
            for channel in stream._claimed - stream._channels.keys():
                # Requests are written in order on this socket. A later registration will
                # use a new request ID, so an old subscribe reply cannot make it ready.
                request_id = self.in_flight.pop(channel, None)
                if request_id is not None:
                    self.pending.pop(request_id)
                self.accepted.discard(channel)
                await self._request(channel, add=False)
                stream._claimed.discard(channel)
            if not stream._subscriptions:
                return

            missing = stream._channels.keys() - self.accepted - self.in_flight.keys()
            for channel in islice(missing, REQUEST_WINDOW - len(self.pending)):
                if channel in stream._channels:
                    await self._request(channel, add=True)

            _, next_ack = next(iter(self.pending.values()), (None, None))
            deadline = next_ack
            if not self.connected:
                deadline = min(next_ack or self.connect_deadline, self.connect_deadline)
            try:
                async with asyncio.timeout_at(deadline):
                    await stream._changed.wait()
            except TimeoutError:
                raise _Retry("Theta Terminal 未在限时内确认全部订阅") from None


class ThetaStream:
    """Run Terminal I/O on a worker thread. Callbacks must return promptly.

    Each registration receives ready after both stream types have been acknowledged
    for every contract. Ticks may precede ready. Retry invalidates all active
    registrations before another socket delivers ticks. Rejected ends that registration.
    """

    def __init__(self, url: str):
        self.url = validate_origin(url, "ws")
        self._lock = threading.Lock()
        self._thread = None
        self._loop = None
        self._closed = False
        self._shutdown = asyncio.Event()
        self._changed = asyncio.Event()
        self._subscriptions: set[_Subscription] = set()
        self._channels: dict[Channel, set[_Subscription]] = {}
        self._claimed: set[Channel] = set()
        self._ids = count()
        self._connection = None
        self._attempt = None
        self._reconnect_reason = None
        self._retry_delay = 0.5

    def register(self, symbols: Iterable[Symbol], on_message, on_status) -> _Subscription:
        channels = frozenset((symbol, kind) for symbol in symbols for kind in ("QUOTE", "TRADE"))
        if not channels:
            raise ValueError("Theta Terminal 订阅至少需要一个期权合约")
        sub = _Subscription(channels, on_message, on_status)
        with self._lock:
            if self._closed:
                raise RuntimeError("Theta Terminal WebSocket 已关闭")
            if self._thread is None:
                self._loop = asyncio.new_event_loop()
                self._thread = threading.Thread(target=self._run_thread, name="theta-stream", daemon=True)
                self._thread.start()
            self._loop.call_soon_threadsafe(self._add, sub)
        return sub

    def unregister(self, subscription: _Subscription) -> None:
        subscription.cancelled.set()
        with self._lock:
            if not self._closed and self._loop is not None:
                self._loop.call_soon_threadsafe(self._remove, subscription)

    def reconnect(self, reason: str) -> None:
        with self._lock:
            if not self._closed and self._loop is not None:
                self._loop.call_soon_threadsafe(self._interrupt, reason)

    def close(self) -> None:
        with self._lock:
            if not self._closed:
                self._closed = True
                if self._loop is not None:
                    self._loop.call_soon_threadsafe(self._stop)
            thread = self._thread
        if thread is not None and thread is not threading.current_thread():
            thread.join()

    def _add(self, sub):
        if sub.cancelled.is_set():
            return
        self._subscriptions.add(sub)
        for channel in sub.channels:
            self._channels.setdefault(channel, set()).add(sub)
        if self._connection is not None:
            self._connection.add(sub)
        self._changed.set()

    def _remove(self, sub):
        if sub not in self._subscriptions:
            return
        self._subscriptions.remove(sub)
        for channel in sub.channels:
            subscribers = self._channels[channel]
            subscribers.remove(sub)
            if not subscribers:
                del self._channels[channel]
        if self._connection is not None:
            self._connection.waiting.pop(sub, None)
        self._changed.set()

    def _reject(self, sub, reason):
        self._remove(sub)
        sub.status("rejected", reason)

    def _interrupt(self, reason):
        if self._connection is not None and self._reconnect_reason is None:
            self._reconnect_reason = reason
            self._attempt.cancel()

    def _stop(self):
        for sub in tuple(self._subscriptions):
            sub.cancelled.set()
            self._remove(sub)
        self._changed.set()
        self._shutdown.set()

    def _run_thread(self):
        try:
            self._loop.run_until_complete(self._run())
        finally:
            self._loop.close()

    async def _exchange(self, ws):
        connection = self._connection = _Connection(self, ws)
        tasks = (asyncio.create_task(connection.read()), asyncio.create_task(connection.write()))
        try:
            done, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            for task in done:
                task.result()
        finally:
            self._connection = None
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)

    def _retry(self, reason):
        for sub in tuple(self._subscriptions):
            sub.status("retry", reason)

    async def _serve(self, http):
        async with AsyncExitStack() as stack:
            rejected = False
            try:
                ws = await stack.enter_async_context(http.ws_connect(
                    self.url, timeout=ClientWSTimeout(ws_close=2), heartbeat=10))
                await self._exchange(ws)
                return False
            except asyncio.CancelledError:
                error = self._reconnect_reason or "Theta Terminal WebSocket 已断开"
            except _Rejected as exc:
                error, rejected = str(exc), True
            except WSServerHandshakeError as exc:
                error = f"Theta Terminal WebSocket 握手失败 (HTTP {exc.status})"
                rejected = exc.status in (401, 403)
            except _Retry as exc:
                error = str(exc)
            except (ClientError, OSError, TimeoutError) as exc:
                error = f"Theta Terminal WebSocket 连接中断 ({type(exc).__name__})"

            # Invalidate before the old socket's close handshake can block.
            if rejected:
                for sub in tuple(self._subscriptions):
                    self._reject(sub, error)
            else:
                self._retry(error)
            return True

    async def _run(self):
        async def reject_redirect(_session, _context, _params):
            raise _Rejected("Theta Terminal WebSocket 不接受重定向")

        trace = TraceConfig()
        trace.on_request_redirect.append(reject_redirect)
        async with ClientSession(timeout=ClientTimeout(total=7), trace_configs=[trace]) as http:
            while not self._shutdown.is_set():
                if not self._subscriptions:
                    self._changed.clear()
                    await self._changed.wait()
                    continue

                self._reconnect_reason = None
                self._attempt = asyncio.create_task(self._serve(http))
                try:
                    retry = await self._attempt
                finally:
                    self._attempt = None

                if retry and self._subscriptions:
                    try:
                        await asyncio.wait_for(self._shutdown.wait(), timeout=self._retry_delay)
                    except TimeoutError:
                        self._retry_delay = min(15, self._retry_delay * 2)
