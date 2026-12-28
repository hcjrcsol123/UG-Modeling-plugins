"""Standalone, persistent supervisor for a single NX journal batch.

The coordination directory is shared with the GUI launcher.  The gate uses
CreateFileW with no sharing, and active.json tracks supervisor_pid/child_pid
so stale markers can be auto-cleaned and stuck journal runners can be
terminated safely without touching ugraf.exe or the MCP server process.
"""
from __future__ import annotations

import base64
import ctypes
from ctypes import wintypes
from datetime import datetime, timezone
import json
import locale
import math
import os
from pathlib import Path
import re
import stat as stat_module
import subprocess
import sys
from typing import Any, Optional

MIN_TIMEOUT_SECONDS = 1.0
MAX_TIMEOUT_SECONDS = 86400.0
_MAX_OUTPUT_BYTES = 65536
_ID = re.compile(r"[A-Za-z0-9][A-Za-z0-9_-]{0,63}\Z", re.ASCII)
_RESERVED = {"CON", "PRN", "AUX", "NUL", *(f"COM{i}" for i in range(1, 10)), *(f"LPT{i}" for i in range(1, 10))}
_PROCESS_NAMES = {"ugraf.exe", "run_journal.exe", "m2jsonlhelper.exe", "nxsketchmcp.bridgehelper.exe"}
_PROTECTED_NX_IMAGE_NAME = "ugraf.exe"
_JOURNAL_CHILD_IMAGE_NAMES = {
    "run_journal.exe",
    "python.exe",
    "pythonw.exe",
    "pwsh.exe",
    "powershell.exe",
    "cmd.exe",
}
_PROCESS_TERMINATE = 0x0001
_PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
_SYNCHRONIZE = 0x00100000
_STILL_ACTIVE = 259
_WAIT_OBJECT_0 = 0x00000000
_WAIT_TIMEOUT = 0x00000102
_ERROR_ACCESS_DENIED = 5
_ERROR_INSUFFICIENT_BUFFER = 122


def _now() -> str:
    return datetime.now(timezone.utc).isoformat()


def _windows() -> None:
    if os.name != "nt":
        raise OSError("NX journal supervision is available only on Windows")


def _root() -> Path:
    _windows()
    # Match .NET Environment.GetFolderPath(UserProfile) without trusting an
    # environment override that could split the coordination domain.
    profile = ctypes.create_unicode_buffer(32768)
    shell = ctypes.WinDLL("shell32", use_last_error=True)
    shell.SHGetFolderPathW.argtypes = [wintypes.HWND, ctypes.c_int, wintypes.HANDLE,
                                      wintypes.DWORD, wintypes.LPWSTR]
    shell.SHGetFolderPathW.restype = ctypes.c_long
    if shell.SHGetFolderPathW(None, 40, None, 0, profile) != 0 or not Path(profile.value).is_absolute():
        raise OSError("Windows user profile directory is unavailable")
    return Path(profile.value) / ".codex" / "nx-sketch-mcp" / "journal-coordination"


def _id(value: Any) -> str:
    if not isinstance(value, str) or not _ID.fullmatch(value) or value.upper() in _RESERVED:
        raise ValueError("operation_id must be 1-64 ASCII letters, digits, underscores or hyphens, starting with a letter or digit, and not a reserved Windows name")
    return value


def _json_write(path: Path, obj: dict[str, Any]) -> None:
    temp = path.with_name(path.name + ".tmp")
    with temp.open("w", encoding="utf-8", newline="\n") as stream:
        json.dump(obj, stream, ensure_ascii=False, allow_nan=False, indent=2)
        stream.write("\n")
        stream.flush()
        os.fsync(stream.fileno())
    os.replace(temp, path)


def _read(path: Path) -> dict[str, Any]:
    with path.open("r", encoding="utf-8") as stream:
        data = json.load(stream)
    if not isinstance(data, dict):
        raise ValueError("invalid operation record")
    return data


def _validate(request: Any) -> tuple[dict[str, Any], bytes]:
    if not isinstance(request, dict):
        raise ValueError("request must be an object")
    allowed = {"operation_id", "language", "script_path", "script_content", "args", "observation_root", "timeout_seconds"}
    if set(request) - allowed or not {"operation_id", "language", "args", "observation_root", "timeout_seconds"} <= set(request):
        raise ValueError("request has missing or unsupported fields")
    operation_id = _id(request["operation_id"])
    language = request["language"]
    if language not in ("python", "csharp"):
        raise ValueError("language must be python or csharp")
    if language == "csharp":
        raise ValueError("csharp journals are unavailable until execution is verified")
    if ("script_path" in request) == ("script_content" in request):
        raise ValueError("provide exactly one of script_path or script_content")
    source = None
    if "script_path" in request:
        value = request["script_path"]
        if not isinstance(value, str) or not value or not Path(value).is_absolute():
            raise ValueError("script_path must be an absolute existing file")
        source_path = Path(value).resolve(strict=True)
        if not source_path.is_file():
            raise ValueError("script_path must be an absolute existing file")
        source = str(source_path)
        script = source_path.read_bytes()
    else:
        if not isinstance(request["script_content"], str):
            raise ValueError("script_content must be a string")
        script = request["script_content"].encode("utf-8")
    args = request["args"]
    if not isinstance(args, list) or any(not isinstance(arg, str) or "\0" in arg for arg in args):
        raise ValueError("args must be an array of strings without NUL characters")
    value = request["observation_root"]
    if not isinstance(value, str) or not value or not Path(value).is_absolute():
        raise ValueError("observation_root must be an absolute existing directory")
    root = Path(value).resolve(strict=True)
    if not root.is_dir():
        raise ValueError("observation_root must be an absolute existing directory")
    timeout = request["timeout_seconds"]
    if isinstance(timeout, bool) or not isinstance(timeout, (int, float)) or not math.isfinite(timeout) or not MIN_TIMEOUT_SECONDS <= timeout <= MAX_TIMEOUT_SECONDS:
        raise ValueError("timeout_seconds must be between 1 and 86400 seconds")
    return {"operation_id": operation_id, "language": language, "source_path": source,
            "args": args, "observation_root": str(root), "timeout_seconds": float(timeout)}, script


def submit(request: dict[str, Any], *, nx_executable: Path | None) -> dict[str, Any]:
    """Reserve an operation ID and start its detached supervisor; never replay an ID."""
    _windows()
    normalized, script = _validate(request)
    if nx_executable is None:
        raise ValueError("Configure launch.nx_executable to select the NX installation for this journal.")
    runner = nx_executable.with_name("run_journal.exe")
    if not runner.is_file():
        raise ValueError("The selected NX installation has no run_journal.exe beside ugraf.exe.")
    normalized["runner"] = str(runner)
    root = _root()
    operations = root / "operations"
    operations.mkdir(parents=True, exist_ok=True)
    directory = operations / normalized["operation_id"]
    try:
        directory.mkdir()
    except FileExistsError as exc:
        raise ValueError("operation_id is already reserved; replay is prohibited") from exc
    extension = ".py" if normalized["language"] == "python" else ".cs"
    frozen = directory / ("journal" + extension)
    frozen.write_bytes(script)
    normalized["frozen_script_path"] = str(frozen)
    _json_write(directory / "request.json", normalized)
    record = {"operation_id": normalized["operation_id"], "status": "STARTING", "created_at": _now(),
              "request": normalized, "session_observations": {"before": "unknown", "after": "unknown"}}
    _json_write(directory / "state.json", record)
    try:
        subprocess.Popen([sys.executable, str(Path(__file__).resolve()), "--supervise", normalized["operation_id"]],
                         stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                         close_fds=True, creationflags=subprocess.CREATE_NO_WINDOW | subprocess.DETACHED_PROCESS)
    except OSError as exc:
        record.update(status="FAILED", finished_at=_now(), error="supervisor could not be started: " + str(exc), dispatched=False)
        _json_write(directory / "state.json", record)
        return record
    # Return our original record; reading here would race the supervisor's first update.
    return record


def get(operation_id: str) -> dict[str, Any]:
    """Read the durable operation state without changing or recovering it."""
    directory = _root() / "operations" / _id(operation_id)
    try:
        record = _read(directory / "state.json")
    except FileNotFoundError as exc:
        if directory.is_dir():
            return {"operation_id": operation_id, "status": "UNKNOWN", "error": "reserved operation has no complete state record", "state_is_last_recorded": True, "supervisor_health": "unknown"}
        raise ValueError("operation_id not found") from exc
    record["state_is_last_recorded"] = True
    record["supervisor_health"] = "unknown"
    for name in ("stdout", "stderr"):
        path = directory / (name + ".bin")
        if path.exists():
            with path.open("rb") as stream:
                data = stream.read(_MAX_OUTPUT_BYTES + 1)
            bounded = data[:_MAX_OUTPUT_BYTES]
            try:
                decoded = bounded.decode("utf-8", errors="strict")
                encoding = "utf-8"
            except UnicodeDecodeError:
                encoding = locale.getencoding()
                decoded = bounded.decode(encoding, errors="replace")
            record[name] = {"path": str(path), "text": decoded, "base64": base64.b64encode(bounded).decode("ascii"),
                            "truncated": len(data) > _MAX_OUTPUT_BYTES, "encoding": encoding,
                            "text_may_contain_replacement": "\ufffd" in decoded}
    file_report_path = directory / "observation-report.json"
    record["file_observations"] = {"status": "unknown", "path": str(file_report_path)}
    try:
        if file_report_path.is_file():
            if file_report_path.stat().st_size <= 262144:
                with file_report_path.open("r", encoding="utf-8") as stream:
                    record["file_observations"] = {"status": "available", "path": str(file_report_path), "data": json.load(stream), "truncated": False}
            else:
                record["file_observations"] = {"status": "available_on_disk", "path": str(file_report_path), "truncated": True}
    except (OSError, ValueError, UnicodeError):
        pass
    model_path = directory / "model-observation.json"
    record["model_observations"] = {"status": "unknown", "path": str(model_path)}
    try:
        if model_path.is_file():
            if model_path.stat().st_size <= 262144:
                with model_path.open("r", encoding="utf-8") as stream:
                    observation = json.load(stream)
                record["model_observations"] = {"status": "available", "path": str(model_path), "data": observation, "truncated": False}
            else:
                record["model_observations"] = {"status": "available_on_disk", "path": str(model_path), "truncated": True}
    except (OSError, ValueError, UnicodeError):
        pass
    return record


def _kernel():
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID,
                                   wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
    kernel.CreateFileW.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    kernel.CloseHandle.restype = wintypes.BOOL
    kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
    kernel.GetExitCodeProcess.restype = wintypes.BOOL
    kernel.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    kernel.WaitForSingleObject.restype = wintypes.DWORD
    kernel.QueryFullProcessImageNameW.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR,
                                                  ctypes.POINTER(wintypes.DWORD)]
    kernel.QueryFullProcessImageNameW.restype = wintypes.BOOL
    kernel.TerminateProcess.argtypes = [wintypes.HANDLE, wintypes.UINT]
    kernel.TerminateProcess.restype = wintypes.BOOL
    return kernel


def _parse_pid(value: Any) -> Optional[int]:
    if isinstance(value, bool) or not isinstance(value, int) or value <= 0:
        return None
    return value


def _get_process_image_name(pid: int) -> Optional[str]:
    """Return the process executable basename on Windows, or None if unavailable."""
    parsed = _parse_pid(pid)
    if parsed is None or os.name != "nt":
        return None
    kernel = _kernel()
    handle = kernel.OpenProcess(_PROCESS_QUERY_LIMITED_INFORMATION, False, parsed)
    if not handle:
        return None
    try:
        buf_len = 1024
        while buf_len <= 32768:
            buf = ctypes.create_unicode_buffer(buf_len)
            size = wintypes.DWORD(buf_len)
            if kernel.QueryFullProcessImageNameW(handle, 0, buf, ctypes.byref(size)):
                if buf.value:
                    return os.path.basename(buf.value)
                return None
            if ctypes.get_last_error() != _ERROR_INSUFFICIENT_BUFFER:
                return None
            buf_len *= 2
        return None
    finally:
        kernel.CloseHandle(handle)


def is_process_alive(pid: int) -> bool:
    """Check whether a process PID is currently alive using Win32 APIs on Windows."""
    parsed = _parse_pid(pid)
    if parsed is None:
        return False
    if os.name != "nt":
        try:
            os.kill(parsed, 0)
            return True
        except ProcessLookupError:
            return False
        except PermissionError:
            return True
        except OSError:
            return False
    kernel = _kernel()
    has_sync = True
    handle = kernel.OpenProcess(_PROCESS_QUERY_LIMITED_INFORMATION | _SYNCHRONIZE, False, parsed)
    if not handle:
        if ctypes.get_last_error() == _ERROR_ACCESS_DENIED:
            has_sync = False
            handle = kernel.OpenProcess(_PROCESS_QUERY_LIMITED_INFORMATION, False, parsed)
            if not handle:
                return ctypes.get_last_error() == _ERROR_ACCESS_DENIED
        else:
            return False
    try:
        exit_code = wintypes.DWORD()
        if not kernel.GetExitCodeProcess(handle, ctypes.byref(exit_code)):
            return False
        if exit_code.value != _STILL_ACTIVE:
            return False
        if has_sync:
            wait_rc = kernel.WaitForSingleObject(handle, 0)
            if wait_rc == _WAIT_OBJECT_0:
                return False
            if wait_rc == _WAIT_TIMEOUT:
                return True
        return True
    finally:
        kernel.CloseHandle(handle)


def _allowed_runner_images() -> frozenset[str]:
    names = set(_JOURNAL_CHILD_IMAGE_NAMES)
    exe_name = os.path.basename(sys.executable).lower() if sys.executable else ""
    if exe_name and exe_name != _PROTECTED_NX_IMAGE_NAME:
        names.add(exe_name)
    return frozenset(names)


def _is_active_journal_pid(pid: Optional[int], *, require_runner_image: bool) -> bool:
    if pid is None or not is_process_alive(pid):
        return False
    image = _get_process_image_name(pid)
    if image is None:
        # Fail closed on Windows when image identity cannot be verified (e.g. elevated/protected PID).
        return os.name != "nt"
    name = os.path.basename(image).lower()
    if name == _PROTECTED_NX_IMAGE_NAME:
        return False
    if require_runner_image and name not in _allowed_runner_images():
        return False
    return True


def _unlink_best_effort(path: Path) -> bool:
    try:
        path.unlink()
        return True
    except FileNotFoundError:
        return True
    except OSError:
        return False


def _find_descendant_pids(root_pid: int) -> Optional[list[int]]:
    """Return descendant PIDs of root_pid via Toolhelp32, or None if snapshot fails."""
    if os.name != "nt":
        return []

    class PROCESSENTRY32W(ctypes.Structure):
        _fields_ = [("dwSize", wintypes.DWORD), ("cntUsage", wintypes.DWORD), ("th32ProcessID", wintypes.DWORD),
                    ("th32DefaultHeapID", ctypes.c_size_t), ("th32ModuleID", wintypes.DWORD),
                    ("cntThreads", wintypes.DWORD), ("th32ParentProcessID", wintypes.DWORD),
                    ("pcPriClassBase", wintypes.LONG), ("dwFlags", wintypes.DWORD), ("szExeFile", wintypes.WCHAR * 260)]

    kernel = _kernel()
    kernel.CreateToolhelp32Snapshot.argtypes = [wintypes.DWORD, wintypes.DWORD]
    kernel.CreateToolhelp32Snapshot.restype = wintypes.HANDLE
    kernel.Process32FirstW.argtypes = [wintypes.HANDLE, ctypes.POINTER(PROCESSENTRY32W)]
    kernel.Process32FirstW.restype = wintypes.BOOL
    kernel.Process32NextW.argtypes = [wintypes.HANDLE, ctypes.POINTER(PROCESSENTRY32W)]
    kernel.Process32NextW.restype = wintypes.BOOL
    snapshot = kernel.CreateToolhelp32Snapshot(2, 0)
    if snapshot == ctypes.c_void_p(-1).value:
        return None
    children_map: dict[int, list[int]] = {}
    try:
        item = PROCESSENTRY32W()
        item.dwSize = ctypes.sizeof(item)
        ok = kernel.Process32FirstW(snapshot, ctypes.byref(item))
        while ok:
            children_map.setdefault(int(item.th32ParentProcessID), []).append(int(item.th32ProcessID))
            ok = kernel.Process32NextW(snapshot, ctypes.byref(item))
        if ctypes.get_last_error() != 18:  # ERROR_NO_MORE_FILES
            return None
    finally:
        kernel.CloseHandle(snapshot)
    descendants: list[int] = []
    seen = {root_pid}
    stack = list(children_map.get(root_pid, ()))
    while stack:
        pid = stack.pop()
        if pid in seen:
            continue
        seen.add(pid)
        descendants.append(pid)
        stack.extend(children_map.get(pid, ()))
    return descendants


def _terminate_pid_win32(pid: int) -> bool:
    if os.name != "nt":
        return False
    kernel = _kernel()
    handle = kernel.OpenProcess(_PROCESS_TERMINATE, False, pid)
    if not handle:
        return not is_process_alive(pid)
    try:
        ok = bool(kernel.TerminateProcess(handle, 1))
        return ok or not is_process_alive(pid)
    finally:
        kernel.CloseHandle(handle)


def _terminate_single_process(pid: int, *, tree: bool, force: bool) -> bool:
    """Terminate a verified non-ugraf, non-self process."""
    if pid == os.getpid():
        return False
    image = _get_process_image_name(pid)
    if os.name == "nt" and image is None:
        return False
    if image is not None and os.path.basename(image).lower() == _PROTECTED_NX_IMAGE_NAME:
        return False
    if os.name == "nt":
        cmd = ["taskkill", "/PID", str(pid)]
        if tree:
            cmd.append("/T")
        if force:
            cmd.append("/F")
        try:
            proc = subprocess.run(
                cmd,
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=10.0,
                creationflags=subprocess.CREATE_NO_WINDOW,
                check=False,
            )
            if proc.returncode == 0 or not is_process_alive(pid):
                return True
        except (OSError, subprocess.TimeoutExpired):
            pass
        if force:
            return _terminate_pid_win32(pid)
        return not is_process_alive(pid)
    return False


def cleanup_stale_active_journal(journal_root: Path) -> dict[str, Any]:
    """Inspect active.json under journal_root and remove it if corrupt or stale."""
    marker = Path(journal_root) / "active.json"
    if not marker.exists():
        return {"cleaned": False, "active": False, "reason": "no_active_marker"}
    try:
        record = _read(marker)
    except FileNotFoundError:
        return {"cleaned": False, "active": False, "reason": "no_active_marker"}
    except (OSError, ValueError, UnicodeError):
        cleaned = _unlink_best_effort(marker)
        return {"cleaned": cleaned, "active": False, "reason": "corrupt_marker"}

    child_pid = _parse_pid(record.get("child_pid"))
    supervisor_pid = _parse_pid(record.get("supervisor_pid"))
    child_active = _is_active_journal_pid(child_pid, require_runner_image=True)
    supervisor_active = (
        supervisor_pid is not None
        and supervisor_pid != os.getpid()
        and _is_active_journal_pid(supervisor_pid, require_runner_image=True)
    )
    if child_active or supervisor_active:
        return {"cleaned": False, "active": True, "reason": "journal_running", "record": record}

    cleaned = _unlink_best_effort(marker)
    return {
        "cleaned": cleaned,
        "active": False,
        "reason": "stale_process_exited",
        "stale_record": record,
    }


def terminate_active_journal(journal_root: Path, force: bool = True) -> dict[str, Any]:
    """Safely terminate stuck journal runner/supervisor PIDs recorded in active.json.

    Never terminates ugraf.exe or the current process (os.getpid()).
    """
    marker = Path(journal_root) / "active.json"
    if not marker.exists():
        return {
            "terminated": False,
            "cleaned": False,
            "terminated_pids": [],
            "skipped_pids": [],
            "reason": "no_active_marker",
        }
    try:
        record = _read(marker)
    except FileNotFoundError:
        return {
            "terminated": False,
            "cleaned": False,
            "terminated_pids": [],
            "skipped_pids": [],
            "reason": "no_active_marker",
        }
    except (OSError, ValueError, UnicodeError):
        cleaned = _unlink_best_effort(marker)
        return {
            "terminated": False,
            "cleaned": cleaned,
            "terminated_pids": [],
            "skipped_pids": [],
            "reason": "corrupt_marker",
        }

    self_pid = os.getpid()
    terminated_pids: list[int] = []
    skipped_pids: list[dict[str, Any]] = []
    failed_pids: list[int] = []
    handled: set[int] = set()

    def _try_terminate(pid: Optional[int], role: str, *, require_runner_image: bool, allow_tree: bool) -> None:
        if pid is None or pid in handled:
            return
        handled.add(pid)
        if pid == self_pid:
            skipped_pids.append({"pid": pid, "role": role, "reason": "current_process_self"})
            return
        if not is_process_alive(pid):
            skipped_pids.append({"pid": pid, "role": role, "reason": "not_alive"})
            return
        image = _get_process_image_name(pid)
        if image is None:
            if os.name == "nt":
                skipped_pids.append({"pid": pid, "role": role, "reason": "unverified_image_name"})
                return
            image_lower = None
        else:
            image_lower = os.path.basename(image).lower()
        if image_lower == _PROTECTED_NX_IMAGE_NAME:
            skipped_pids.append({"pid": pid, "role": role, "image_name": image, "reason": "protected_ugraf_process"})
            return
        if require_runner_image and image_lower is not None and image_lower not in _allowed_runner_images():
            skipped_pids.append({"pid": pid, "role": role, "image_name": image, "reason": "unexpected_image_name"})
            return

        if allow_tree and force:
            descendants = _find_descendant_pids(pid)
            if descendants is not None:
                protected_descendants = False
                safe_descendants: list[int] = []
                for desc_pid in descendants:
                    if desc_pid == self_pid:
                        protected_descendants = True
                        skipped_pids.append({"pid": desc_pid, "role": "descendant", "reason": "current_process_self"})
                        continue
                    desc_image = _get_process_image_name(desc_pid)
                    if desc_image is None:
                        if os.name == "nt":
                            protected_descendants = True
                            skipped_pids.append({"pid": desc_pid, "role": "descendant", "reason": "unverified_image_name"})
                            continue
                    elif os.path.basename(desc_image).lower() == _PROTECTED_NX_IMAGE_NAME:
                        protected_descendants = True
                        skipped_pids.append({"pid": desc_pid, "role": "descendant", "image_name": desc_image, "reason": "protected_ugraf_process"})
                        continue
                    safe_descendants.append(desc_pid)
                if not protected_descendants:
                    if _terminate_single_process(pid, tree=True, force=True):
                        terminated_pids.append(pid)
                    else:
                        failed_pids.append(pid)
                    return
                for desc_pid in reversed(safe_descendants):
                    if desc_pid in handled or not is_process_alive(desc_pid):
                        continue
                    handled.add(desc_pid)
                    if _terminate_single_process(desc_pid, tree=False, force=True):
                        terminated_pids.append(desc_pid)
                    else:
                        failed_pids.append(desc_pid)
            if _terminate_single_process(pid, tree=False, force=True):
                terminated_pids.append(pid)
            else:
                failed_pids.append(pid)
            return

        if _terminate_single_process(pid, tree=False, force=force):
            terminated_pids.append(pid)
        else:
            failed_pids.append(pid)

    child_pid = _parse_pid(record.get("child_pid"))
    supervisor_pid = _parse_pid(record.get("supervisor_pid"))
    _try_terminate(child_pid, "child", require_runner_image=True, allow_tree=True)
    _try_terminate(supervisor_pid, "supervisor", require_runner_image=True, allow_tree=False)

    still_alive_failed = [pid for pid in failed_pids if is_process_alive(pid)]
    cleaned = False if still_alive_failed else _unlink_best_effort(marker)
    skip_reasons = {entry.get("reason") for entry in skipped_pids}
    if still_alive_failed:
        reason = "terminate_failed"
    elif terminated_pids:
        reason = "terminated"
    elif "protected_ugraf_process" in skip_reasons:
        reason = "skipped_protected_process"
    elif "current_process_self" in skip_reasons:
        reason = "skipped_self_process"
    elif "unverified_image_name" in skip_reasons:
        reason = "skipped_unverified_image"
    elif "unexpected_image_name" in skip_reasons:
        reason = "skipped_unexpected_image"
    elif failed_pids:
        reason = "terminate_failed"
    else:
        reason = "no_live_journal_process"

    return {
        "terminated": bool(terminated_pids),
        "cleaned": cleaned,
        "terminated_pids": terminated_pids,
        "skipped_pids": skipped_pids,
        "reason": reason,
        "record": record,
    }


def _gate(root: Path):
    kernel = _kernel()
    handle = kernel.CreateFileW(str(root / "gate.lock"), 0xC0000000, 0, None, 4, 0x80, None)
    if handle == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    return kernel, handle


def _processes() -> list[dict[str, Any]]:
    class PROCESSENTRY32W(ctypes.Structure):
        _fields_ = [("dwSize", wintypes.DWORD), ("cntUsage", wintypes.DWORD), ("th32ProcessID", wintypes.DWORD),
                    ("th32DefaultHeapID", ctypes.c_size_t), ("th32ModuleID", wintypes.DWORD),
                    ("cntThreads", wintypes.DWORD), ("th32ParentProcessID", wintypes.DWORD),
                    ("pcPriClassBase", wintypes.LONG), ("dwFlags", wintypes.DWORD), ("szExeFile", wintypes.WCHAR * 260)]
    kernel = _kernel()
    kernel.CreateToolhelp32Snapshot.argtypes = [wintypes.DWORD, wintypes.DWORD]
    kernel.CreateToolhelp32Snapshot.restype = wintypes.HANDLE
    kernel.Process32FirstW.argtypes = [wintypes.HANDLE, ctypes.POINTER(PROCESSENTRY32W)]
    kernel.Process32FirstW.restype = wintypes.BOOL
    kernel.Process32NextW.argtypes = [wintypes.HANDLE, ctypes.POINTER(PROCESSENTRY32W)]
    kernel.Process32NextW.restype = wintypes.BOOL
    snapshot = kernel.CreateToolhelp32Snapshot(2, 0)
    if snapshot == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        item = PROCESSENTRY32W()
        item.dwSize = ctypes.sizeof(item)
        found = []
        ok = kernel.Process32FirstW(snapshot, ctypes.byref(item))
        while ok:
            if item.szExeFile.lower() in _PROCESS_NAMES:
                found.append({"name": item.szExeFile, "pid": item.th32ProcessID})
            ok = kernel.Process32NextW(snapshot, ctypes.byref(item))
        error = ctypes.get_last_error()
        if error != 18:  # ERROR_NO_MORE_FILES
            raise ctypes.WinError(error)
        return found
    finally:
        kernel.CloseHandle(snapshot)


def _snapshot(root: Path) -> dict[str, Any]:
    entries: dict[str, Any] = {}
    errors: list[str] = []
    def onerror(error: OSError) -> None:
        errors.append(str(error))
    for base, dirs, files in os.walk(root, onerror=onerror, followlinks=False):
        for name in dirs + files:
            path = Path(base) / name
            try:
                item = path.lstat()
                entries[str(path)] = {"size": item.st_size, "mtime_ns": item.st_mtime_ns,
                                      "mode": item.st_mode}
                if name in dirs and (path.is_symlink() or
                        getattr(item, "st_file_attributes", 0) & stat_module.FILE_ATTRIBUTE_REPARSE_POINT):
                    dirs.remove(name)
                    errors.append("not traversed (reparse point): " + str(path))
            except OSError as exc:
                if name in dirs:
                    dirs.remove(name)  # Unknown directory type must not be traversed.
                errors.append(str(exc))
    return {"entries": entries, "errors": errors}


def _diff(before: dict[str, Any], after: dict[str, Any]) -> dict[str, Any]:
    a, b = before["entries"], after["entries"]
    return {"created": sorted(b.keys() - a.keys()), "deleted": sorted(a.keys() - b.keys()),
            "modified": sorted(key for key in a.keys() & b.keys() if a[key] != b[key]),
            "before_errors": before["errors"], "after_errors": after["errors"],
            "limitations": "Metadata snapshots only (size, modification time, mode); no hashes; transient or metadata-preserving changes may be missed. Links and Windows reparse-point directories are not traversed; skipped paths and errors make coverage incomplete; concurrent changes are not isolated."}


def _completed_model_observation(path: Path) -> str | None:
    """Return the script outcome only for a complete wrapper observation."""
    try:
        observation = _read(path)
    except (OSError, ValueError, UnicodeError):
        return None
    outcome = observation.get("script_outcome")
    before, after, changes = (observation.get(key) for key in ("before", "after", "changes"))
    if outcome not in ("RETURNED", "RAISED"):
        return None
    if not all(isinstance(snapshot, dict) and snapshot.get("complete") is True
               and isinstance(snapshot.get("parts"), list)
               and isinstance(snapshot.get("errors"), list) and not snapshot["errors"]
               for snapshot in (before, after)):
        return None
    if not isinstance(changes, dict) or not all(isinstance(changes.get(key), list)
                                                  for key in ("added", "removed", "modified")):
        return None
    return outcome


def _supervise(operation_id: str) -> None:
    root = _root()
    directory = root / "operations" / _id(operation_id)
    state_path = directory / "state.json"
    # A durable one-shot claim prevents duplicate CLI invocations from ever
    # dispatching the same reserved ID, including after a supervisor crash.
    try:
        descriptor = os.open(directory / "supervisor.claim", os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    except FileExistsError:
        return
    with os.fdopen(descriptor, "w", encoding="utf-8") as claim:
        claim.write(_now())
        claim.flush()
        os.fsync(claim.fileno())
    record = _read(state_path)
    if record.get("status") != "STARTING":
        return
    request = _read(directory / "request.json")
    marker = root / "active.json"
    kernel = handle = None
    proc = None
    marked = False
    dispatched = False
    try:
        kernel, handle = _gate(root)
        if marker.exists():
            cleanup = cleanup_stale_active_journal(root)
            if cleanup.get("active"):
                record.update(status="REJECTED", dispatched=False, error="journal coordination marker already exists",
                              active_journal=cleanup.get("record"), finished_at=_now())
                _json_write(state_path, record)
                return
        # Exclusive creation while holding the gate: crashes thereafter leave a persistent stop sign.
        started_utc = _now()
        marker_payload: dict[str, Any] = {
            "operation_id": operation_id,
            "created_at": started_utc,
            "started_utc": started_utc,
            "supervisor_pid": os.getpid(),
            "child_pid": None,
            "journal_path": str(request.get("frozen_script_path", "")),
        }
        with marker.open("x", encoding="utf-8") as stream:
            json.dump(marker_payload, stream, ensure_ascii=False, allow_nan=False, indent=2)
            stream.write("\n")
            stream.flush()
            os.fsync(stream.fileno())
        marked = True
        busy = _processes()
        if busy:
            record.update(status="REJECTED", dispatched=False, error="NX-related processes are present", processes=busy, finished_at=_now())
            _json_write(state_path, record)
            marker.unlink()
            marked = False
            return
        before = _snapshot(Path(request["observation_root"]))
        _json_write(directory / "observation-before.json", before)
        record.update(status="RUNNING", started_at=_now(), dispatched=False)
        _json_write(state_path, record)
        if request["language"] == "python":
            wrapper = Path(__file__).with_name("journal_wrapper.py")
            if not wrapper.is_file():
                raise FileNotFoundError("journal Python observation wrapper is unavailable")
            command = [request["runner"], str(wrapper), "-args", request["frozen_script_path"],
                       str(directory / "model-observation.json"), *request["args"]]
        else:
            command = [request["runner"], request["frozen_script_path"], "-args", *request["args"]]
        nx_bin = Path(request["runner"]).parent
        child_env = os.environ.copy()
        child_env["UGII_BASE_DIR"] = str(nx_bin.parent)
        child_env.pop("UGII_ROOT_DIR", None)
        child_env["PATH"] = os.pathsep.join((str(nx_bin), child_env.get("PATH", "")))
        with (directory / "stdout.bin").open("wb") as out, (directory / "stderr.bin").open("wb") as err:
            proc = subprocess.Popen(command, env=child_env,
                                    stdin=subprocess.DEVNULL, stdout=out, stderr=err, close_fds=True,
                                    creationflags=subprocess.CREATE_NO_WINDOW)
            dispatched = True
            marker_payload["child_pid"] = proc.pid
            _json_write(marker, marker_payload)
            record.update(dispatched=True, runner_pid=proc.pid)
            _json_write(state_path, record)
            try:
                exit_code = proc.wait(timeout=request["timeout_seconds"])
            except subprocess.TimeoutExpired:
                record.update(status="UNKNOWN", error="runner exceeded timeout; outcome remains unknown", timed_out_at=_now())
                _json_write(state_path, record)
                proc.wait()  # Never kill or release the gate while the runner is alive.
                return  # Persistent UNKNOWN marker is never cleared automatically.
        after = _snapshot(Path(request["observation_root"]))
        _json_write(directory / "observation-after.json", after)
        report = _diff(before, after)
        report_path = directory / "observation-report.json"
        _json_write(report_path, report)
        outcome = _completed_model_observation(directory / "model-observation.json")
        if outcome is None or (exit_code == 0 and outcome != "RETURNED"):
            record.update(status="UNKNOWN", exit_code=exit_code, finished_at=_now(),
                          observation_report_path=str(report_path),
                          error="model observation is incomplete or contradicts runner exit; outcome remains unknown")
            _json_write(state_path, record)
            return  # Keep the persistent marker until explicit recovery.
        record.update(status="SUCCEEDED" if exit_code == 0 else "FAILED", exit_code=exit_code,
                      finished_at=_now(), observation_report_path=str(report_path))
        _json_write(state_path, record)
        marker.unlink()
        marked = False
    except Exception as exc:
        # After Popen succeeds, any loss of observation is conservatively UNKNOWN.
        record.update(status="UNKNOWN" if dispatched else "FAILED", error=f"{type(exc).__name__}: {exc}",
                      dispatched=dispatched, finished_at=_now())
        try:
            _json_write(state_path, record)
            if marked and not dispatched:
                marker.unlink()
                marked = False
        finally:
            if proc is not None and proc.poll() is None:
                proc.wait()
    finally:
        if kernel is not None and handle is not None:
            kernel.CloseHandle(handle)


def _main() -> int:
    if len(sys.argv) != 3 or sys.argv[1] != "--supervise":
        return 2
    try:
        _supervise(sys.argv[2])
    except Exception:
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(_main())
