import asyncio
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

from aiohttp import web

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from theta_stream import ThetaStream


SPXW = ("SPXW", 20261203, 6800000, "C")
NDXP = ("NDXP", 20261203, 25500000, "P")


def ack(request, response="SUBSCRIBED"):
    return {"header": {"type": "REQ_RESPONSE", "status": "CONNECTED",
                       "response": response, "req_id": request["id"]}}


def tick(symbol, kind):
    root, expiry, strike, right = symbol
    quote = {"ms_of_day": 34200123, "bid_size": 7, "bid_exchange": 5,
             "bid": 110.2, "bid_condition": 50, "ask_size": 7, "ask_exchange": 5,
             "ask": 110.5, "ask_condition": 50, "date": 20261203}
    trade = {"ms_of_day": 34200456, "sequence": 772942264, "size": 10,
             "condition": 18, "price": 0.31, "exchange": 31, "date": 20260702}
    return {"header": {"type": kind, "status": "CONNECTED"},
            "contract": {"security_type": "OPTION", "root": root, "expiration": expiry,
                         "strike": strike, "right": right},
            kind.lower(): quote if kind == "QUOTE" else trade}


class ThetaStreamTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.requests = asyncio.Queue()
        self.connections = []
        self.redirect_target_hits = 0
        self.release_close = None
        app = web.Application()
        app.router.add_get("/v1/events", self.serve)
        app.router.add_get("/redirect", self.redirect)
        app.router.add_get("/redirect-target", self.redirect_target)
        self.server = web.AppRunner(app)
        await self.server.setup()
        site = web.TCPSite(self.server, "127.0.0.1", 0)
        await site.start()
        self.origin = f"ws://127.0.0.1:{self.server.addresses[0][1]}"
        self.stream = ThetaStream(self.origin + "/v1/events")

    async def asyncTearDown(self):
        await asyncio.to_thread(self.stream.close)
        await self.server.cleanup()

    async def serve(self, request):
        ws = web.WebSocketResponse(autoclose=False)
        await ws.prepare(request)
        self.connections.append(ws)
        await ws.send_json({"header": {"type": "STATUS", "status": "DISCONNECTED"}})
        async for message in ws:
            self.requests.put_nowait((ws, message.json()))
        if self.release_close is not None:
            await self.release_close.wait()
        return ws

    async def redirect(self, request):
        raise web.HTTPFound("/redirect-target")

    async def redirect_target(self, request):
        self.redirect_target_hits += 1
        return web.Response()

    async def register(self, symbol, stream=None):
        if stream is None:
            stream = self.stream
        loop = asyncio.get_running_loop()
        events = asyncio.Queue()

        def on_message(message):
            loop.call_soon_threadsafe(events.put_nowait, message)

        def on_status(status, error):
            loop.call_soon_threadsafe(events.put_nowait, (status, error))

        registration = await asyncio.to_thread(stream.register, [symbol], on_message, on_status)
        return registration, events

    async def receive(self, queue):
        return await asyncio.wait_for(queue.get(), timeout=5)

    async def get_requests(self, count):
        rows = [await self.receive(self.requests) for _ in range(count)]
        ws = rows[0][0]
        self.assertTrue(all(connection is ws for connection, _ in rows))
        return ws, {(request["contract"]["root"], request["req_type"]): request
                    for _, request in rows}

    async def subscribe_both(self):
        (es, es_events), (nq, nq_events) = await asyncio.gather(
            self.register(SPXW), self.register(NDXP))
        ws, requests = await self.get_requests(4)
        self.assertEqual(len(self.connections), 1)
        for request in requests.values():
            await ws.send_json(ack(request))
        self.assertEqual(await self.receive(es_events), ("ready", None))
        self.assertEqual(await self.receive(nq_events), ("ready", None))
        return ws, es, es_events, nq, nq_events

    async def test_readiness_is_correlated_per_request_and_ticks_route_on_one_connection(self):
        (_, es_events), (_, nq_events) = await asyncio.gather(
            self.register(SPXW), self.register(NDXP))
        ws, requests = await self.get_requests(4)
        self.assertEqual(len(self.connections), 1)
        self.assertEqual(len({request["id"] for request in requests.values()}), 4)
        spxw_quote = requests["SPXW", "QUOTE"]
        self.assertEqual(spxw_quote, {
            "msg_type": "STREAM", "sec_type": "OPTION", "req_type": "QUOTE",
            "add": True, "id": spxw_quote["id"],
            "contract": {"root": "SPXW", "expiration": 20261203, "strike": 6800000,
                         "right": "C"},
        })
        await ws.send_json(ack(requests["NDXP", "TRADE"]))
        await ws.send_json(ack(spxw_quote))
        await ws.send_json(ack(spxw_quote))
        await ws.send_json(ack({"id": max(r["id"] for r in requests.values()) + 100}))
        await ws.send_json(tick(SPXW, "QUOTE"))
        await ws.send_json(tick(NDXP, "TRADE"))
        self.assertEqual(await self.receive(es_events),
                         {"ev": "Q", "sym": SPXW, "t": 1796308200123,
                          "bp": 110.2, "ap": 110.5})
        self.assertEqual(await self.receive(nq_events),
                         {"ev": "T", "sym": NDXP, "t": 1782999000456, "p": 0.31, "s": 10})
        await ws.send_json(ack(requests["NDXP", "QUOTE"]))
        self.assertEqual(await self.receive(nq_events), ("ready", None))
        self.assertTrue(es_events.empty())
        await ws.send_json(ack(requests["SPXW", "TRADE"]))
        self.assertEqual(await self.receive(es_events), ("ready", None))

    async def test_add_second_family_after_first_is_ready(self):
        _, es_events = await self.register(SPXW)
        ws, initial = await self.get_requests(2)
        for req in initial.values():
            await ws.send_json(ack(req))
        self.assertEqual(await self.receive(es_events), ("ready", None))

        _, nq_events = await self.register(NDXP)
        same_ws, added = await self.get_requests(2)
        self.assertIs(same_ws, ws)
        for req in added.values():
            await ws.send_json(ack(req))
        self.assertEqual(await self.receive(nq_events), ("ready", None))
        self.assertEqual(len(self.connections), 1)

    async def test_unregister_releases_only_unshared_contracts(self):
        ws, es, es_events, _, nq_events = await self.subscribe_both()
        es_replacement, replacement_events = await self.register(SPXW)
        self.assertEqual(await self.receive(replacement_events), ("ready", None))
        self.stream.unregister(es)
        await ws.send_json(tick(SPXW, "QUOTE"))
        self.assertEqual((await self.receive(replacement_events))["sym"], SPXW)
        self.stream.unregister(es_replacement)
        same_ws, requests = await self.get_requests(2)
        self.assertIs(same_ws, ws)
        self.assertEqual(set(requests), {("SPXW", "QUOTE"), ("SPXW", "TRADE")})
        self.assertTrue(all(request["add"] is False for request in requests.values()))
        await ws.send_json(tick(SPXW, "QUOTE"))
        await ws.send_json(tick(NDXP, "QUOTE"))
        self.assertEqual((await self.receive(nq_events))["sym"], NDXP)
        self.assertTrue(es_events.empty())
        self.assertTrue(replacement_events.empty())
        self.assertEqual(len(self.connections), 1)

    async def test_socket_close_retries_both_before_resubscription(self):
        initial_ws, _, es_events, _, nq_events = await self.subscribe_both()
        await initial_ws.close()
        for events in (es_events, nq_events):
            self.assertEqual((await self.receive(events))[0], "retry")
        ws, requests = await self.get_requests(4)
        self.assertIsNot(ws, initial_ws)
        await ws.send_json(tick(NDXP, "TRADE"))
        self.assertEqual((await self.receive(nq_events))["sym"], NDXP)
        for request in requests.values():
            await ws.send_json(ack(request))
        self.assertEqual(await self.receive(es_events), ("ready", None))
        self.assertEqual(await self.receive(nq_events), ("ready", None))

    async def test_unacknowledged_channel_forces_retry_without_partial_readiness(self):
        with patch("theta_stream.ACK_TIMEOUT", 0.5):
            (_, es_events), (_, nq_events) = await asyncio.gather(
                self.register(SPXW), self.register(NDXP))
            ws, requests = await self.get_requests(4)
            for channel in (("NDXP", "QUOTE"), ("NDXP", "TRADE"), ("SPXW", "QUOTE")):
                await ws.send_json(ack(requests[channel]))
            self.assertEqual(await self.receive(nq_events), ("ready", None))
            state, error = await self.receive(es_events)
            self.assertEqual(state, "retry")
            self.assertIn("限时", error)
            self.assertEqual((await self.receive(nq_events))[0], "retry")

    async def test_reconnect_removes_only_departed_channels_from_previous_socket(self):
        ws, es, es_events, _, nq_events = await self.subscribe_both()
        await ws.close()
        self.assertEqual((await self.receive(es_events))[0], "retry")
        self.assertEqual((await self.receive(nq_events))[0], "retry")
        self.stream.unregister(es)
        replacement, requests = await self.get_requests(4)
        self.assertIsNot(replacement, ws)
        for (root, _), request in requests.items():
            self.assertEqual(request["add"], root == "NDXP")
            if request["add"]:
                await replacement.send_json(ack(request))
        self.assertEqual(await self.receive(nq_events), ("ready", None))
        self.assertTrue(es_events.empty())

    async def test_terminal_reports_upstream_disconnect_before_socket_closes(self):
        ws, _, es_events, _, nq_events = await self.subscribe_both()
        self.release_close = asyncio.Event()
        await ws.send_json({"header": {"type": "STATUS", "status": "DISCONNECTED"}})
        try:
            for events in (es_events, nq_events):
                self.assertEqual((await asyncio.wait_for(events.get(), timeout=1))[0], "retry")
        finally:
            self.release_close.set()
        replacement, _ = await self.get_requests(4)
        self.assertIsNot(replacement, ws)

    async def test_caller_can_refresh_shared_connection(self):
        ws, _, es_events, _, nq_events = await self.subscribe_both()
        self.stream.reconnect("重新补数")
        self.assertEqual(await self.receive(es_events), ("retry", "重新补数"))
        self.assertEqual(await self.receive(nq_events), ("retry", "重新补数"))
        replacement, _ = await self.get_requests(4)
        self.assertIsNot(replacement, ws)

    async def test_entitlement_rejection_does_not_interrupt_other_root(self):
        (_, es_events), (_, nq_events) = await asyncio.gather(
            self.register(SPXW), self.register(NDXP))
        ws, requests = await self.get_requests(4)
        await ws.send_json(ack(requests["SPXW", "QUOTE"]))
        await ws.send_json(ack(requests["SPXW", "TRADE"], "MAX_STREAMS_REACHED"))
        await ws.send_json(ack(requests["NDXP", "TRADE"]))
        await ws.send_json(ack(requests["NDXP", "QUOTE"]))
        status, error = await self.receive(es_events)
        self.assertEqual(status, "rejected")
        self.assertIn("MAX_STREAMS_REACHED", error)
        self.assertEqual(await self.receive(nq_events), ("ready", None))
        same_ws, unsubs = await self.get_requests(2)
        self.assertIs(same_ws, ws)
        self.assertEqual(set(unsubs), {("SPXW", "QUOTE"), ("SPXW", "TRADE")})
        self.assertTrue(all(not request["add"] for request in unsubs.values()))
        self.assertTrue(es_events.empty())
        self.assertEqual(len(self.connections), 1)

    async def test_redirect_is_rejected_before_target_request(self):
        stream = ThetaStream(self.origin + "/redirect")
        try:
            _, events = await self.register(SPXW, stream)
            status, _ = await self.receive(events)
            self.assertEqual(status, "rejected")
            self.assertEqual(self.redirect_target_hits, 0)
        finally:
            await asyncio.to_thread(stream.close)

    def test_remote_plaintext_and_embedded_credentials_are_rejected(self):
        for url in ("ws://example.com/v1/events", "ws://127.0.0.1.example.com/v1/events",
                    "wss://user:secret@example.com/v1/events"):
            with self.subTest(url=url), self.assertRaises(ValueError):
                ThetaStream(url)


if __name__ == "__main__":
    unittest.main()
