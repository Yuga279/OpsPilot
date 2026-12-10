from dataclasses import dataclass


@dataclass
class RagServiceError(Exception):
    """A typed service error returned as {"error": {code, message, retryable}}."""

    status_code: int
    code: str
    message: str
    retryable: bool = False

    def __str__(self) -> str:
        return f"{self.code}: {self.message}"

    def to_body(self) -> dict[str, dict[str, object]]:
        return {
            "error": {
                "code": self.code,
                "message": self.message,
                "retryable": self.retryable,
            }
        }


def validation_error(message: str, code: str = "validation_error") -> RagServiceError:
    return RagServiceError(400, code, message)


def dimension_mismatch(message: str) -> RagServiceError:
    return RagServiceError(409, "dimension_mismatch", message)


def provider_rate_limited() -> RagServiceError:
    return RagServiceError(
        429, "provider_rate_limited", "The embedding provider rate limit was reached.", True
    )


def provider_unavailable(message: str = "The embedding provider is unavailable.") -> RagServiceError:
    return RagServiceError(503, "provider_unavailable", message, True)


def provider_rejected(status: int) -> RagServiceError:
    return RagServiceError(
        502, "provider_rejected", f"The embedding provider rejected the request (HTTP {status})."
    )


def vector_store_unavailable(message: str = "The vector store is unavailable.") -> RagServiceError:
    return RagServiceError(503, "vector_store_unavailable", message, True)
