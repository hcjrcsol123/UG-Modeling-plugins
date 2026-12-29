"""Runtime configuration for the local bridge connection."""

from __future__ import annotations

from dataclasses import dataclass
import math
from pathlib import Path
import re
import subprocess
from typing import Any

from .jsonutil import loads_unique


DEFAULT_TIMEOUT_SECONDS = 45.0
MIN_TIMEOUT_SECONDS = 0.1
MAX_TIMEOUT_SECONDS = 300.0
_PIPE_NAME = re.compile(r"^[A-Za-z0-9_.-]{1,128}$", re.ASCII)
_BRIDGE_FAMILY = re.compile(r"^(?:UG11|NX\d+)$", re.ASCII)
_VERSION_PATTERN = re.compile(r"^(\d+)(?:\.\d+){1,3}$", re.ASCII)
_ALLOWED_KEYS = {"pipe_name", "token_file", "helper_path", "timeout_seconds", "launch"}
_CONNECTION_KEYS = {"pipe_name", "token_file", "helper_path"}


class ConfigError(ValueError):
    """Invalid or unusable local runtime configuration."""


@dataclass(frozen=True, slots=True)
class LaunchConfig:
    nx_executable: Path
    startup_directory: Path
    ready_timeout_seconds: float = 30.0
    shortcut_path: Path | None = None
    nx_mode: bool = False
    bridge_family: str = "NX2506"
    nxopen_version: str = "2506.0.0.0"


@dataclass(frozen=True, slots=True)
class BridgeConfig:
    pipe_name: str | None
    token_file: Path | None
    helper_path: Path | None
    timeout_seconds: float = DEFAULT_TIMEOUT_SECONDS
    launch: LaunchConfig | None = None
    config_path: Path | None = None

    @property
    def configured(self) -> bool:
        return self.pipe_name is not None


def _version_major(value: Any) -> int | None:
    if not isinstance(value, str):
        return None
    match = _VERSION_PATTERN.fullmatch(value)
    return int(match.group(1)) if match else None


def _absolute_file_path(value: Any, field: str, *, must_exist: bool) -> Path:
    if not isinstance(value, str) or not value:
        raise ConfigError(f"{field} must be an absolute file path")
    path = Path(value)
    if not path.is_absolute():
        raise ConfigError(f"{field} must be an absolute file path")
    try:
        resolved = path.resolve(strict=must_exist)
    except OSError as exc:
        raise ConfigError(f"{field} does not identify an existing file") from exc
    if must_exist and not resolved.is_file():
        raise ConfigError(f"{field} does not identify a file")
    if not must_exist and resolved.exists() and not resolved.is_file():
        raise ConfigError(f"{field} must not identify a directory")
    return resolved


def _launch_from_object(raw: Any) -> LaunchConfig:
    if not isinstance(raw, dict) or set(raw) - {
        "nx_executable", "startup_directory", "ready_timeout_seconds", "shortcut_path", "nx_mode",
        "bridge_family", "nxopen_version",
    } or not {"nx_executable", "startup_directory"} <= set(raw):
        raise ConfigError("launch requires nx_executable and startup_directory, with optional ready_timeout_seconds")
    nx_executable = _absolute_file_path(raw["nx_executable"], "launch.nx_executable", must_exist=True)
    if nx_executable.name.lower() != "ugraf.exe":
        raise ConfigError("launch.nx_executable must identify ugraf.exe")
    directory_value = raw["startup_directory"]
    if not isinstance(directory_value, str) or not directory_value or not Path(directory_value).is_absolute():
        raise ConfigError("launch.startup_directory must be an absolute existing directory")
    try:
        startup_directory = Path(directory_value).resolve(strict=True)
    except OSError as exc:
        raise ConfigError("launch.startup_directory must be an absolute existing directory") from exc
    if not startup_directory.is_dir():
        raise ConfigError("launch.startup_directory must be an absolute existing directory")
    if startup_directory.name.lower() != "startup":
        raise ConfigError("launch.startup_directory must identify the NX user directory's startup subdirectory")
    startup_dlls = {path.name.lower() for path in startup_directory.iterdir() if path.suffix.lower() == ".dll"}
    if startup_dlls != {"m2startup.dll"}:
        raise ConfigError("launch.startup_directory must contain only M2Startup.dll as a startup DLL")
    timeout = raw.get("ready_timeout_seconds", 30.0)
    if isinstance(timeout, bool) or not isinstance(timeout, (int, float)):
        raise ConfigError("launch.ready_timeout_seconds must be a number")
    timeout = float(timeout)
    if not math.isfinite(timeout) or not 1.0 <= timeout <= 30.0:
        raise ConfigError("launch.ready_timeout_seconds must be between 1 and 30")
    shortcut = None
    if "shortcut_path" in raw:
        shortcut = _absolute_file_path(raw["shortcut_path"], "launch.shortcut_path", must_exist=True)
        if shortcut.suffix.lower() != ".lnk":
            raise ConfigError("launch.shortcut_path must identify a Windows shortcut")
    nx_mode = raw.get("nx_mode", False)
    if not isinstance(nx_mode, bool) or (shortcut and nx_mode):
        raise ConfigError("launch.nx_mode is a boolean for direct executable launches")
    family = raw.get("bridge_family", "NX2506")
    version = raw.get("nxopen_version", "2506.0.0.0")
    version_major = _version_major(version)
    if (
        ("bridge_family" in raw) != ("nxopen_version" in raw)
        or not isinstance(family, str)
        or not _BRIDGE_FAMILY.fullmatch(family)
        or version_major is None
        or version_major < 11
    ):
        raise ConfigError("launch.bridge_family and launch.nxopen_version must identify a supported bridge build")
    return LaunchConfig(nx_executable, startup_directory, timeout, shortcut, nx_mode, family, version)


def config_from_object(raw: Any, *, config_path: Path | None = None) -> BridgeConfig:
    if not isinstance(raw, dict):
        raise ConfigError("configuration must be a JSON object")
    unknown = set(raw) - _ALLOWED_KEYS
    if unknown:
        names = ", ".join(sorted(str(key) for key in unknown))
        raise ConfigError(f"unsupported configuration key(s): {names}")

    present = _CONNECTION_KEYS.intersection(raw)
    if present and present != _CONNECTION_KEYS:
        missing = ", ".join(sorted(_CONNECTION_KEYS - present))
        raise ConfigError(f"bridge configuration is incomplete; missing: {missing}")

    timeout = raw.get("timeout_seconds", DEFAULT_TIMEOUT_SECONDS)
    if isinstance(timeout, bool) or not isinstance(timeout, (int, float)):
        raise ConfigError("timeout_seconds must be a number")
    timeout = float(timeout)
    if not math.isfinite(timeout) or not MIN_TIMEOUT_SECONDS <= timeout <= MAX_TIMEOUT_SECONDS:
        raise ConfigError(
            f"timeout_seconds must be between {MIN_TIMEOUT_SECONDS:g} and {MAX_TIMEOUT_SECONDS:g}"
        )

    if not present:
        if "launch" in raw:
            raise ConfigError("launch requires a complete bridge configuration")
        return BridgeConfig(None, None, None, timeout)

    pipe_name = raw["pipe_name"]
    if not isinstance(pipe_name, str) or not _PIPE_NAME.fullmatch(pipe_name):
        raise ConfigError("pipe_name must be a simple local pipe name (1 to 128 ASCII letters, digits, '.', '_' or '-')")
    token_file = _absolute_file_path(raw["token_file"], "token_file", must_exist=False)
    helper_path = _absolute_file_path(raw["helper_path"], "helper_path", must_exist=True)
    launch = _launch_from_object(raw["launch"]) if "launch" in raw else None
    return BridgeConfig(pipe_name, token_file, helper_path, timeout, launch, config_path)


def load_config(path: str | Path) -> BridgeConfig:
    config_path = Path(path)
    try:
        text = config_path.read_text(encoding="utf-8")
    except OSError as exc:
        raise ConfigError("configuration file could not be read") from exc
    try:
        raw = loads_unique(text)
    except (ValueError, UnicodeError) as exc:
        raise ConfigError(f"configuration is not valid UTF-8 JSON: {exc}") from exc
    config = config_from_object(raw, config_path=config_path.resolve())
    if config.launch:
        native_root = Path(__file__).resolve().parents[2] / "native"
        if "bridge_family" in raw["launch"] and native_root.is_dir():
            expected = native_root / config.launch.bridge_family
            if config.helper_path != (expected / "M2" / "M2JsonlHelper.exe").resolve() or config.launch.startup_directory != (expected / "nx-profile" / "startup").resolve():
                raise ConfigError("The helper and startup paths must belong to the selected bridge family.")
        # All STDIO clients, including legacy Python entry points, use the A1 selection.
        executable = config.launch.nx_executable
        root = str(executable.parent.parent)
        discovery = Path(__file__).resolve().parents[2] / "tools/diagnostics/find-nx-installations.ps1"
        try:
            result = subprocess.run(
                ["pwsh.exe", "-NoProfile", "-NonInteractive", "-File", str(discovery),
                 "-NxRoot", root, "-SelectRoot", root],
                stdin=subprocess.DEVNULL, capture_output=True, check=True, timeout=30,
            )
            report = loads_unique(result.stdout.decode("utf-8-sig"))
        except (OSError, ValueError, subprocess.SubprocessError) as exc:
            raise ConfigError("Could not identify the configured NX installation. Check PowerShell 7 and launch.nx_executable.") from exc
        if report.get("result") != "selected":
            raise ConfigError("The selected NX installation does not match the configured bridge family and NX major version.")
        candidates = report.get("candidates")
        selected_root = report.get("selected_root")
        candidate = None
        if isinstance(candidates, list):
            if isinstance(selected_root, str):
                target = selected_root.casefold()
                candidate = next(
                    (
                        item for item in candidates
                        if isinstance(item, dict) and isinstance(item.get("root"), str) and item["root"].casefold() == target
                    ),
                    None,
                )
            if candidate is None and candidates and isinstance(candidates[0], dict):
                candidate = candidates[0]
        if candidate is None or Path(candidate["files"]["ugraf"]["path"]) != executable:
            raise ConfigError("The selected NX installation does not match the configured bridge family and NX major version.")
        actual_major = _version_major(candidate["files"]["nxopen"].get("file_version"))
        configured_major = _version_major(config.launch.nxopen_version)
        if actual_major is None or actual_major < 11 or configured_major != actual_major:
            raise ConfigError("The selected NX installation does not match the configured bridge family and NX major version.")
        if actual_major == 11 and config.launch.bridge_family != "UG11":
            raise ConfigError("UG11 (NX 11) requires bridge_family='UG11'.")
    return config
