import functools
import logging

from fastapi import WebSocket

logger = logging.getLogger(__name__)


def with_ws_auth(endpoint_func):
    """Wrap a WebSocket endpoint with token-based authorization."""
    @functools.wraps(endpoint_func)
    async def wrapper(*args, **kwargs):
        # FastAPI injects the connection using the endpoint's parameter name.
        websocket = next((arg for arg in (*args, *kwargs.values()) if isinstance(arg, WebSocket)), None)
        if websocket is None:
            raise TypeError("A WebSocket argument is required for a WebSocket endpoint.")

        expected_token = getattr(websocket.app.state, "auth_token", "")
        if expected_token:
            client_token = websocket.headers.get("X-MARS-Auth") or websocket.query_params.get("token")
            if client_token != expected_token:
                logger.warning("WebSocket connection denied for %s: invalid token.", websocket.url.path)
                await websocket.close(code=1008, reason="Unauthorized")
                return

        return await endpoint_func(*args, **kwargs)

    return wrapper