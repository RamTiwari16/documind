"""The internal API key is enforced by default for every route of the real app (default-deny)."""

import pytest
from fastapi import FastAPI, WebSocket
from fastapi.testclient import TestClient
from pydantic import BaseModel
from starlette.websockets import WebSocketDisconnect

from app.api.security import INTERNAL_API_KEY_HEADER
from app.config import Settings
from app.main import create_app
from tests.conftest import TEST_API_KEY


class Payload(BaseModel):
    question: str


def _app_with_unguarded_route(settings: Settings) -> FastAPI:
    """A route with NO per-route auth, like a future /v1/chat whose developer forgot it."""
    app = create_app(settings)

    @app.post("/v1/anything")
    def anything(payload: Payload) -> dict[str, str]:
        return {"echo": payload.question}

    @app.websocket("/ws")
    async def websocket_endpoint(websocket: WebSocket) -> None:
        await websocket.accept()
        await websocket.send_text("hello")
        await websocket.close()

    return app


@pytest.fixture
def client(settings: Settings) -> TestClient:
    return TestClient(_app_with_unguarded_route(settings))


def test_health_is_public(client: TestClient) -> None:
    assert client.get("/health").status_code == 200


def test_route_without_per_route_auth_still_requires_the_api_key(client: TestClient) -> None:
    response = client.post("/v1/anything", json={"question": "hi"})

    assert response.status_code == 401


def test_request_with_a_wrong_api_key_is_rejected(client: TestClient) -> None:
    response = client.post(
        "/v1/anything", json={"question": "hi"}, headers={INTERNAL_API_KEY_HEADER: "wrong"}
    )

    assert response.status_code == 401


def test_request_with_an_empty_api_key_is_rejected(client: TestClient) -> None:
    response = client.post(
        "/v1/anything", json={"question": "hi"}, headers={INTERNAL_API_KEY_HEADER: ""}
    )

    assert response.status_code == 401


def test_request_with_the_correct_api_key_is_accepted(client: TestClient) -> None:
    response = client.post(
        "/v1/anything", json={"question": "hi"}, headers={INTERNAL_API_KEY_HEADER: TEST_API_KEY}
    )

    assert response.status_code == 200
    assert response.json() == {"echo": "hi"}


def test_unauthenticated_malformed_body_is_rejected_before_it_is_parsed(client: TestClient) -> None:
    response = client.post(
        "/v1/anything", content=b"{not json", headers={"Content-Type": "application/json"}
    )

    assert response.status_code == 401


def test_authenticated_malformed_body_reaches_validation(client: TestClient) -> None:
    response = client.post(
        "/v1/anything",
        content=b"{not json",
        headers={"Content-Type": "application/json", INTERNAL_API_KEY_HEADER: TEST_API_KEY},
    )

    assert response.status_code == 422


def test_unknown_paths_do_not_reveal_whether_they_exist_without_a_key(client: TestClient) -> None:
    assert client.get("/does-not-exist").status_code == 401
    assert client.get("/v1/anything").status_code == 401


def test_rejection_does_not_reveal_the_expected_key(client: TestClient) -> None:
    response = client.post(
        "/v1/anything", json={"question": "hi"}, headers={INTERNAL_API_KEY_HEADER: "wrong"}
    )

    assert TEST_API_KEY not in response.text


def test_websocket_without_the_api_key_is_refused(client: TestClient) -> None:
    with pytest.raises(WebSocketDisconnect), client.websocket_connect("/ws"):
        pass


def test_websocket_with_a_wrong_api_key_is_refused(client: TestClient) -> None:
    with (
        pytest.raises(WebSocketDisconnect),
        client.websocket_connect("/ws", headers={INTERNAL_API_KEY_HEADER: "wrong"}),
    ):
        pass


def test_websocket_with_the_correct_api_key_is_accepted(client: TestClient) -> None:
    with client.websocket_connect("/ws", headers={INTERNAL_API_KEY_HEADER: TEST_API_KEY}) as socket:
        assert socket.receive_text() == "hello"
