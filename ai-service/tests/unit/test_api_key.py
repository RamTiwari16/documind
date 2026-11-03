from fastapi import Depends, FastAPI
from fastapi.testclient import TestClient

from app.api.security import INTERNAL_API_KEY_HEADER, require_internal_api_key
from app.config import Settings
from tests.conftest import TEST_API_KEY


def _client(settings: Settings) -> TestClient:
    app = FastAPI()
    app.state.settings = settings

    @app.get("/protected", dependencies=[Depends(require_internal_api_key)])
    def protected() -> dict[str, str]:
        return {"data": "secret"}

    return TestClient(app)


def test_request_without_the_api_key_is_rejected(settings: Settings) -> None:
    response = _client(settings).get("/protected")

    assert response.status_code == 401


def test_request_with_a_wrong_api_key_is_rejected(settings: Settings) -> None:
    response = _client(settings).get("/protected", headers={INTERNAL_API_KEY_HEADER: "wrong"})

    assert response.status_code == 401


def test_request_with_an_empty_api_key_is_rejected(settings: Settings) -> None:
    response = _client(settings).get("/protected", headers={INTERNAL_API_KEY_HEADER: ""})

    assert response.status_code == 401


def test_request_with_the_correct_api_key_is_accepted(settings: Settings) -> None:
    response = _client(settings).get("/protected", headers={INTERNAL_API_KEY_HEADER: TEST_API_KEY})

    assert response.status_code == 200
    assert response.json() == {"data": "secret"}


def test_rejection_does_not_reveal_the_expected_key(settings: Settings) -> None:
    response = _client(settings).get("/protected", headers={INTERNAL_API_KEY_HEADER: "wrong"})

    assert TEST_API_KEY not in response.text
