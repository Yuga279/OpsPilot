def pytest_configure(config):
    config.addinivalue_line(
        "markers", "failure_injection: failure-injection tests (ADR 0015); select with -m failure_injection"
    )
