"""Exceptions that stop an investigation run."""


class RunStopped(Exception):
    """Base class: the run ends without a normal graph completion."""


class InvestigationFailed(RunStopped):
    """The run fails with a contract error code (result outcome Failed)."""

    def __init__(self, code: str, message: str) -> None:
        super().__init__(f"{code}: {message}")
        self.code = code
        self.message = message


class RunCancelled(RunStopped):
    """Cancellation was requested; stop at the node boundary (result Cancelled)."""


class TaskInactive(RunStopped):
    """A .NET callback answered 409 task_not_active: stop without posting a result."""


class CallbackUnavailable(RunStopped):
    """A .NET callback kept failing after bounded retries; stop and keep the checkpoint."""


class CallbackRejected(Exception):
    """A callback answered a non-retryable 4xx (other than 409)."""

    def __init__(self, status_code: int, message: str = "") -> None:
        super().__init__(f"callback rejected with HTTP {status_code} {message}".strip())
        self.status_code = status_code


class OutputValidationError(ValueError):
    """Model output parsed against the schema but failed a semantic check."""
