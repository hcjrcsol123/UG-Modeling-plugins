"""Interpret existing failure results without guessing their root cause."""

from __future__ import annotations

import re
from typing import Any


_ERROR_MESSAGES = {"message", "operation_message", "operation_error", "rollback_error",
                   "analysis_message", "error_message", "exception_message"}


def _is_error_message(key: str) -> bool:
    return key in _ERROR_MESSAGES or key.endswith(("_error_message", "_exception_message"))


def native_evidence_diagnostic(value: Any) -> dict[str, Any] | None:
    """Classify explicit reported text/types, without returning the private text."""
    strings: list[str] = []

    def collect(item: Any) -> None:
        if isinstance(item, dict):
            for key, entry in item.items():
                if isinstance(entry, str) and (_is_error_message(key) or key in {"operation_exception", "exception_type"}
                                               or key.endswith("_exception_type")):
                    strings.append(entry)
                elif isinstance(entry, (dict, list)):
                    collect(entry)
        elif isinstance(item, list):
            for entry in item:
                collect(entry)

    if isinstance(value, str):
        strings.append(value)
    else:
        collect(value)
    code_match = next((match for text in strings if (match := re.search(
        r"FlexNet Licensing error:\s*(-?\d+)(?:\s*,\s*(-?\d+))?", text, re.IGNORECASE))), None)
    reported: dict[str, Any] = {}
    if code_match:
        reported["license_error_code"] = code_match.group(1)
        if code_match.group(2) is not None:
            reported["license_minor_code"] = code_match.group(2)
    for text in strings:
        lowered = text.casefold()
        if ("cannot connect to license server" in lowered or
                "can't connect to license server" in lowered or
                "license server is not reachable" in lowered):
            reported.update(cause="license_server_unreachable_reported",
                    next_step="The error reports that the license server cannot be reached. Ask the license administrator to check the server and network connection; do not share license configuration.")
            break
        elif (("no such feature exists" in lowered and ("licens" in lowered or "flexnet" in lowered)) or "license feature not found" in lowered):
            reported.update(cause="license_feature_missing_reported",
                    next_step="The operation reports a missing license feature. Ask the license administrator to check the feature required by this operation.")
            break
        elif ("missingmethodexception" in lowered or "typeloadexception" in lowered or
                "could not load file or assembly" in lowered or "dedicated bridge assemblies are missing" in lowered):
            reported.update(cause="interface_load_failure_reported",
                    next_step="The error reports an interface or assembly load failure. Check the installed bridge files and their compatibility with the selected NX version; compatibility is not yet confirmed.")
            break
    return reported or None


_PRIVATE_TEXT = re.compile(
    r"(?:[A-Za-z]:[\\/]|\\\\[^\\\s]+\\|(?:https?://)|"
    r"\b(?:SPLM_LICENSE_SERVER|UGS_LICENSE_SERVER|NX_SKETCH_MCP_M2_TOKEN_FILE)\b|"
    r"\b(?:token|server)\s*[=:]\s*\S+|\b\d{1,5}@[^\s,;]+|"
    r"\blicense server system\s+(?!(?:cannot|could|is|was|has|not)\b)[^\s.,;:]+)", re.IGNORECASE)


def sanitize_message(message: str) -> str:
    return "Error details contain private data; inspect local evidence." if _PRIVATE_TEXT.search(message) else message


def sanitize_operation_failure(value: Any) -> Any:
    """Limit redaction to sensitive text in error and exception message fields."""
    if isinstance(value, list):
        return [sanitize_operation_failure(item) for item in value]
    if not isinstance(value, dict):
        return value
    result = {}
    for key, entry in value.items():
        if isinstance(entry, str) and _is_error_message(key):
            result[key] = sanitize_message(entry)
        else:
            result[key] = sanitize_operation_failure(entry)
    return result


def bridge_error_message(message: str) -> str:
    return sanitize_message(message[:1000])


def bridge_diagnostic(code: str, message: str, *, outcome_unknown: bool = False, operation_id_available: bool = False,
                      native_code: int | None = None) -> dict[str, Any]:
    actions = {
        "BRIDGE_UNCONFIGURED": "Configure the bridge session or load the bridge in an existing NX session.",
        "BRIDGE_NOT_READY": "Check that the selected NX session loaded M2Entry, then retry the connection probe.",
        "BRIDGE_UNAVAILABLE": "Check the installed helper and whether the selected NX bridge is running; inspect its local startup log if present.",
        "BRIDGE_TIMEOUT": "Check the selected NX session and bridge responsiveness. A timeout alone does not identify a license or network fault.",
        "BRIDGE_PROTOCOL_ERROR": "Check that the installed helper and NX bridge are compatible versions; the cause is not yet confirmed.",
        "TRANSPORT_ERROR": "The helper could not complete the local bridge exchange. Check the selected NX session and local bridge; the point of failure is unconfirmed.",
        "AUTHORIZATION_REQUIRED": "Check the current bridge session and ownership authorization; this code does not establish an NX license failure.",
    }
    result: dict[str, Any] = {
        "layer": "bridge_ipc" if code == "TRANSPORT_ERROR" else ("bridge" if code in actions else "bridge_or_operation"), "code": code, "cause": "unconfirmed",
        "next_step": actions.get(code, "Inspect the returned error and the current operation or ownership state; its cause is not confirmed."),
    }
    if native_code is not None:
        result["native_error_code"] = native_code
    result.update(native_evidence_diagnostic(message) or {})
    if outcome_unknown:
        result["next_step"] += (" The operation outcome may be unknown: query its operation_id and do not replay it."
                                if operation_id_available else " The request outcome may be unknown; inspect the session state before proceeding.")
    return result


def readiness_diagnostic(result: dict[str, Any]) -> dict[str, Any]:
    code = result.get("code")
    actions = {
        "READY_TIMEOUT": "Check NX startup and any license dialog, then retry nx_ensure_ready. License and network causes remain unconfirmed.",
        "STARTUP_LOAD_FAILED": "Inspect startup.last_error.txt in the private session directory and check installed bridge/NX compatibility.",
        "INBOUND_ISOLATION_UNAVAILABLE": "Run the read-only local-network diagnostic for the selected NX executable; ask the administrator to review effective policy if needed.",
        "NX_START_FAILED": "Check the selected NX executable and Windows launch error; inspect NX and its license dialog before retrying.",
        "LAUNCH_CONFIGURATION_INVALID": "Check the launch profile and required installed files without sharing private configuration.",
        "LAUNCH_TIMEOUT": "Inspect the NX process before retrying; the launch outcome is not confirmed.",
    }
    return {
        "layer": "launcher" if code != "READY_TIMEOUT" else "bridge_handshake",
        "code": code, "cause": "unconfirmed",
        "next_step": actions.get(code, "Inspect the launcher result and local session state before retrying."),
    }


def operation_diagnostic(value: dict[str, Any]) -> dict[str, Any] | None:
    if value.get("state") not in {"FAILED", "UNKNOWN"}:
        return None
    error = value.get("error")
    code = error.get("code") if isinstance(error, dict) else None
    diagnostic: dict[str, Any] = {
        "layer": "bridge_ipc" if code == "TRANSPORT_ERROR" else "operation", "code": code, "cause": "unconfirmed",
        "next_step": ("The local bridge exchange failed at an unknown point; inspect the session and bridge."
                      if code == "TRANSPORT_ERROR" else
                      "Inspect the returned operation error and evidence. License availability and NX interface compatibility require confirmation for this operation."),
    }
    evidence = native_evidence_diagnostic(value)
    if evidence is not None:
        diagnostic.update(evidence)
    if value.get("state") == "UNKNOWN":
        diagnostic["next_step"] += " Query nx_get_operation, inspect the NX state and possible effects; do not replay or automatically resume writes."
    return diagnostic
