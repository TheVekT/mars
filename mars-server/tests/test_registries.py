import unittest

from fastapi import FastAPI, WebSocket
from fastapi.exceptions import FastAPIError

from mars.core.http.decorators import mars_module, read_scalar
from mars.core.http.registry import MarsRegistry
from mars.core.websocket.registry import MarsWSRegistry, mars_ws_module, ws_endpoint


class RegistryTests(unittest.TestCase):
    def test_invalid_http_route_leaves_no_schema_entry(self):
        registry = MarsRegistry()

        class InvalidResponse:
            pass

        @mars_module("Broken", "/feature")
        class Broken:
            @read_scalar()
            async def invalid(self) -> InvalidResponse:
                return InvalidResponse()

        with self.assertRaises(FastAPIError):
            registry.register(Broken)
        self.assertEqual(registry.generate_schema(), [])
        self.assertEqual(registry.router.routes, [])

        @mars_module("Working", "/feature")
        class Working:
            @read_scalar()
            async def current(self) -> int:
                return 1

        registry.register(Working)
        with self.assertRaisesRegex(ValueError, "already registered"):
            registry.register(Working)
        self.assertEqual(registry.generate_schema()[0]["actions"][0]["endpoint"], "/feature/current")

    def test_invalid_websocket_route_does_not_leave_earlier_routes_registered(self):
        registry = MarsWSRegistry()

        @mars_ws_module("Broken", "/feature")
        class Broken:
            @ws_endpoint("/open")
            async def a_open(self, websocket: WebSocket):
                pass

            @ws_endpoint("/{item}/{item}")
            async def b_invalid(self, websocket: WebSocket):
                pass

        with self.assertRaises(ValueError):
            registry.register(Broken)
        self.assertEqual(registry.generate_schema(), [])
        self.assertEqual(registry.router.routes, [])


class WebSocketTests(unittest.IsolatedAsyncioTestCase):
    async def test_auth_wrapper_accepts_the_endpoint_connection_parameter_name(self):
        registry = MarsWSRegistry()

        @mars_ws_module("Feature", "/feature")
        class Feature:
            @ws_endpoint("/{item}")
            async def stream(self, socket: WebSocket, item: int):
                await socket.accept()
                await socket.send_json({"item": item})
                await socket.close()

        registry.register(Feature)
        app = FastAPI()
        app.state.auth_token = "expected"
        app.include_router(registry.router, prefix="/ws/v1")

        async def connect(headers):
            messages = []

            async def receive():
                return {"type": "websocket.connect"}

            async def send(message):
                messages.append(message)

            await app({
                "type": "websocket", "path": "/ws/v1/feature/12", "scheme": "ws",
                "query_string": b"", "headers": headers, "subprotocols": [],
            }, receive, send)
            return messages

        accepted = await connect([(b"x-mars-auth", b"expected")])
        self.assertEqual([message["type"] for message in accepted], ["websocket.accept", "websocket.send", "websocket.close"])
        self.assertEqual(accepted[1]["text"], '{"item":12}')

        with self.assertLogs("mars.core.websocket.security", level="WARNING"):
            denied = await connect([])
        self.assertEqual(denied, [{"type": "websocket.close", "code": 1008, "reason": "Unauthorized"}])
