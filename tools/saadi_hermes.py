#!/usr/bin/env python3
"""Run one Saadi turn in the laptop's Hermes Agent environment."""

from contextlib import redirect_stdout
import json
import os
import sys


def run(request):
    # Keep provider configuration from the dedicated profile, but bypass local plugins.
    os.environ["HERMES_SAFE_MODE"] = "1"
    os.environ["HERMES_QUIET"] = "1"
    from agent.ssl_verify import install_truststore
    from hermes_cli.config import load_config, split_model_config_default
    from hermes_cli.runtime_provider import resolve_runtime_provider
    from run_agent import AIAgent

    install_truststore()
    configured = load_config().get("model")
    provider = None
    if isinstance(configured, dict):
        provider = configured.get("provider")
        configured = configured.get("default") or configured.get("model")
    if isinstance(configured, dict):
        configured, default_provider = split_model_config_default(configured)
        provider = provider or default_provider
    model = request.get("model") or configured
    if not isinstance(model, str) or not model.strip():
        raise ValueError("A model must be configured in the Hermes profile.")

    runtime = resolve_runtime_provider(requested=provider, target_model=model)
    agent = AIAgent(
        model=model, provider=runtime.get("provider"), requested_provider=runtime.get("requested_provider"),
        base_url=runtime.get("base_url"), api_key=runtime.get("api_key"), api_mode=runtime.get("api_mode"),
        request_overrides=runtime.get("request_overrides"), credential_pool=runtime.get("credential_pool"),
        acp_command=runtime.get("command"), acp_args=runtime.get("args"),
        enabled_toolsets=[], skip_context_files=True, skip_memory=True, skip_background_review=True,
        quiet_mode=True, max_iterations=3,
    )
    if agent.tools:
        raise RuntimeError("Saadi's Hermes runner must not expose native tools.")
    result = agent.run_conversation(user_message=request["input"], system_message=request["system"])
    if not result.get("completed") or not isinstance(result.get("final_response"), str):
        raise RuntimeError("Hermes did not complete the turn.")
    return result["final_response"]


if __name__ == "__main__":
    with redirect_stdout(sys.stderr):
        response = run(json.load(sys.stdin))
    print(response)
