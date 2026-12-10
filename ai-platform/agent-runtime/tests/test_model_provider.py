import unittest
from unittest.mock import Mock, patch

import httpx
from langchain_core.runnables import RunnableLambda
from openrouter.errors import NoResponseError, OpenRouterError
from pydantic import SecretStr

from opspilot_agent.model_provider import create_chat_model
from opspilot_agent.settings import Settings


class ModelProviderTests(unittest.IsolatedAsyncioTestCase):
    def create_settings(self, *, fallback_enabled: bool = True) -> Settings:
        return Settings(
            _env_file=None,
            openrouter_api_key=SecretStr("openrouter-test-key"),
            openrouter_model="openrouter-test-model",
            gemini_fallback_enabled=fallback_enabled,
            gemini_api_key=SecretStr("gemini-test-key") if fallback_enabled else None,
            gemini_model="gemini-test-model" if fallback_enabled else None,
            agent_runtime_to_rag_token=SecretStr("agent-runtime-test-token"),
            dotnet_worker_to_agent_token=SecretStr("dotnet-worker-test-token"),
        )

    def create_transient_error(self) -> httpx.ConnectError:
        request = httpx.Request("POST", "https://openrouter.test")
        return httpx.ConnectError("temporary network failure", request=request)

    def test_transient_primary_failure_uses_gemini_fallback(self) -> None:
        error = self.create_transient_error()

        def fail_primary(_: object) -> str:
            raise error

        primary = RunnableLambda(fail_primary)
        fallback = RunnableLambda(lambda _: "gemini response")

        with (
            patch("opspilot_agent.model_provider.ChatOpenRouter", return_value=primary),
            patch("opspilot_agent.model_provider.ChatGoogleGenerativeAI", return_value=fallback),
        ):
            model = create_chat_model(self.create_settings())

        self.assertEqual(model.invoke("request"), "gemini response")

    def test_openrouter_no_response_uses_gemini_fallback(self) -> None:
        primary = RunnableLambda(
            lambda _: (_ for _ in ()).throw(NoResponseError("no response"))
        )
        fallback = RunnableLambda(lambda _: "gemini response")

        with (
            patch("opspilot_agent.model_provider.ChatOpenRouter", return_value=primary),
            patch("opspilot_agent.model_provider.ChatGoogleGenerativeAI", return_value=fallback),
        ):
            model = create_chat_model(self.create_settings())

        self.assertEqual(model.invoke("request"), "gemini response")

    async def test_async_transient_failure_uses_gemini_fallback(self) -> None:
        error = self.create_transient_error()

        def fail_primary(_: object) -> str:
            raise error

        primary = RunnableLambda(fail_primary)
        fallback = RunnableLambda(lambda _: "gemini async response")

        with (
            patch("opspilot_agent.model_provider.ChatOpenRouter", return_value=primary),
            patch("opspilot_agent.model_provider.ChatGoogleGenerativeAI", return_value=fallback),
        ):
            model = create_chat_model(self.create_settings())

        self.assertEqual(await model.ainvoke("request"), "gemini async response")

    def test_non_transient_primary_failure_is_not_hidden(self) -> None:
        primary = RunnableLambda(lambda _: (_ for _ in ()).throw(ValueError("invalid request")))
        fallback = RunnableLambda(lambda _: "must not run")

        with (
            patch("opspilot_agent.model_provider.ChatOpenRouter", return_value=primary),
            patch("opspilot_agent.model_provider.ChatGoogleGenerativeAI", return_value=fallback),
        ):
            model = create_chat_model(self.create_settings())

        with self.assertRaisesRegex(ValueError, "invalid request"):
            model.invoke("request")

    def test_authentication_failure_is_not_hidden_by_fallback(self) -> None:
        response = httpx.Response(401, request=httpx.Request("POST", "https://openrouter.test"))
        authentication_error = OpenRouterError("unauthorized", response)
        primary = RunnableLambda(lambda _: (_ for _ in ()).throw(authentication_error))
        fallback = RunnableLambda(lambda _: "must not run")

        with (
            patch("opspilot_agent.model_provider.ChatOpenRouter", return_value=primary),
            patch("opspilot_agent.model_provider.ChatGoogleGenerativeAI", return_value=fallback),
        ):
            model = create_chat_model(self.create_settings())

        with self.assertRaises(OpenRouterError):
            model.invoke("request")

    def test_transient_http_status_uses_gemini_fallback(self) -> None:
        for status_code in (408, 429, 500, 503):
            with self.subTest(status_code=status_code):
                response = httpx.Response(
                    status_code,
                    request=httpx.Request("POST", "https://openrouter.test"),
                )
                transient_error = OpenRouterError("temporary failure", response)
                primary = RunnableLambda(
                    lambda _, error=transient_error: (_ for _ in ()).throw(error)
                )
                fallback = RunnableLambda(lambda _: "gemini response")

                with (
                    patch("opspilot_agent.model_provider.ChatOpenRouter", return_value=primary),
                    patch("opspilot_agent.model_provider.ChatGoogleGenerativeAI", return_value=fallback),
                ):
                    model = create_chat_model(self.create_settings())

                self.assertEqual(model.invoke("request"), "gemini response")

    def test_disabled_fallback_does_not_construct_gemini(self) -> None:
        primary = RunnableLambda(lambda _: "openrouter response")

        with (
            patch("opspilot_agent.model_provider.ChatOpenRouter", return_value=primary),
            patch("opspilot_agent.model_provider.ChatGoogleGenerativeAI") as gemini,
        ):
            model = create_chat_model(self.create_settings(fallback_enabled=False))

        gemini.assert_not_called()
        self.assertEqual(model.invoke("request"), "openrouter response")

    def test_structured_output_is_bound_to_both_providers_before_fallback(self) -> None:
        schema = {"type": "object"}
        primary = Mock()
        fallback = Mock()
        primary.with_structured_output.return_value = RunnableLambda(
            lambda _: (_ for _ in ()).throw(self.create_transient_error())
        )
        fallback.with_structured_output.return_value = RunnableLambda(
            lambda _: {"finding": "fallback"}
        )

        with (
            patch("opspilot_agent.model_provider.ChatOpenRouter", return_value=primary),
            patch("opspilot_agent.model_provider.ChatGoogleGenerativeAI", return_value=fallback),
        ):
            model = create_chat_model(self.create_settings())

        structured = model.with_structured_output(schema, strict=True)
        self.assertEqual(structured.invoke("request"), {"finding": "fallback"})
        primary.with_structured_output.assert_called_once_with(schema, strict=True)
        fallback.with_structured_output.assert_called_once_with(schema, strict=True)

    def test_tools_are_bound_to_both_providers_before_fallback(self) -> None:
        tools = [object()]
        primary = Mock()
        fallback = Mock()
        primary.bind_tools.return_value = RunnableLambda(
            lambda _: (_ for _ in ()).throw(self.create_transient_error())
        )
        fallback.bind_tools.return_value = RunnableLambda(lambda _: "tool-bound fallback")

        with (
            patch("opspilot_agent.model_provider.ChatOpenRouter", return_value=primary),
            patch("opspilot_agent.model_provider.ChatGoogleGenerativeAI", return_value=fallback),
        ):
            model = create_chat_model(self.create_settings())

        bound = model.bind_tools(tools, tool_choice="auto")
        self.assertEqual(bound.invoke("request"), "tool-bound fallback")
        primary.bind_tools.assert_called_once_with(tools, tool_choice="auto")
        fallback.bind_tools.assert_called_once_with(tools, tool_choice="auto")


if __name__ == "__main__":
    unittest.main()
