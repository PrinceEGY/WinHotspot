"""Thin reusable Python 3.9+ asyncio client for the WinHotspot v1 session CLI."""
from __future__ import annotations

import asyncio
import json
import math
import os
from pathlib import Path
from typing import Any, NoReturn, Optional

DEFAULT_EXECUTABLE = (
    Path(__file__).resolve().parents[1] / "artifacts" / "win-x64" / "WinHotspot.Cli.exe"
)
DEFAULT_REQUEST_TIMEOUT = 45.0
DEFAULT_CLOSE_TIMEOUT = 15.0
DEFAULT_MAX_LINE_BYTES = 1024 * 1024  # 1 MiB (> 64 KiB for large policy snapshots)


class HotspotError(Exception):
    """Base exception for all WinHotspot client failures."""


class HotspotClosedError(HotspotError):
    """Raised when attempting to use a closed WinHotspotClient."""


class HotspotRequestError(HotspotError):
    """Raised when WinHotspot returns a v1 error envelope (ok=false)."""

    def __init__(
        self,
        code: str,
        message: str = "",
        exit_code: Optional[int] = None,
        reason: Optional[str] = None,
    ) -> None:
        self.reason = reason
        self.code = code
        self.message = message
        self.exit_code = exit_code
        detail = f"{code}: {message}" if message else code
        super().__init__(detail)


class HotspotTransportError(HotspotError):
    """Raised when the subprocess pipe or framing fails and the child is discarded."""


class HotspotTimeoutError(HotspotTransportError, TimeoutError):
    """Raised when a session request exceeds its deadline."""


class HotspotEofError(HotspotTransportError):
    """Raised when the child process exits or closes stdout before replying."""

    def __init__(self, message: str, returncode: Optional[int] = None) -> None:
        self.returncode = returncode
        super().__init__(message)


class HotspotProtocolError(HotspotTransportError):
    """Raised when a response violates the WinHotspot v1 JSONL contract."""


class HotspotResponseTooLargeError(HotspotProtocolError):
    """Raised when a response line exceeds the configured byte limit."""


def _validate_positive_float(name: str, value: float) -> float:
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ValueError(f"{name} must be a positive number.")
    number = float(value)
    if not math.isfinite(number) or number <= 0.0:
        raise ValueError(f"{name} must be a finite positive number.")
    return number


def _validate_positive_int(name: str, value: int) -> int:
    if isinstance(value, bool) or not isinstance(value, int) or value <= 0:
        raise ValueError(f"{name} must be a positive integer.")
    return value


def _is_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _reject_constant(_: str) -> NoReturn:
    # Python's decoder accepts NaN and signed infinities by default.
    raise HotspotProtocolError("WinHotspot emitted an invalid JSON constant.")


class WinHotspotClient:
    """Asyncio subprocess client for a single WinHotspot v1 `session` process.

    Pass the path to a trusted WinHotspot.Cli.exe. The default path is for the
    repository build. Use an async context manager for bounded cleanup.
    Simulation is the default. Set simulate=False explicitly for a live AP.

    - Serializes requests so only one JSON line is in flight at a time.
    - Supports bounded response lines above asyncio's default 64 KiB StreamReader limit.
    - Discards the child process on EOF, timeout, cancellation, or protocol errors so
      callers can recover cleanly by starting a new session.
    - Never passes secrets in command arguments or logs request payloads.
    """

    def __init__(
        self,
        executable: Optional[os.PathLike[str] | str] = None,
        *,
        simulate: bool = True,
        request_timeout: float = DEFAULT_REQUEST_TIMEOUT,
        close_timeout: float = DEFAULT_CLOSE_TIMEOUT,
        max_line_bytes: int = DEFAULT_MAX_LINE_BYTES,
    ) -> None:
        self._executable = Path(executable) if executable is not None else DEFAULT_EXECUTABLE
        self._simulate = bool(simulate)
        self._request_timeout = _validate_positive_float("request_timeout", request_timeout)
        self._close_timeout = _validate_positive_float("close_timeout", close_timeout)
        self._max_line_bytes = _validate_positive_int("max_line_bytes", max_line_bytes)
        self._args = ("session", "--simulate") if self._simulate else ("session",)
        self._lock: Optional[asyncio.Lock] = None
        self._proc: Optional[asyncio.subprocess.Process] = None
        self._closed = False

    def _session_lock(self) -> asyncio.Lock:
        # Python 3.9 binds Lock to the current loop at construction time.
        if self._lock is None:
            self._lock = asyncio.Lock()
        return self._lock

    @property
    def executable(self) -> Path:
        return self._executable

    @property
    def simulate(self) -> bool:
        return self._simulate

    @property
    def closed(self) -> bool:
        return self._closed

    @property
    def is_running(self) -> bool:
        return self._proc is not None and self._proc.returncode is None

    @property
    def pid(self) -> Optional[int]:
        if self._proc is None or self._proc.returncode is not None:
            return None
        return self._proc.pid

    async def __aenter__(self) -> WinHotspotClient:
        await self.open()
        return self

    async def __aexit__(self, exc_type: Any, exc: Any, tb: Any) -> None:
        await self.close()

    async def open(self) -> None:
        """Ensure the managed session subprocess is running."""
        async with self._session_lock():
            if self._closed:
                raise HotspotClosedError("WinHotspotClient is closed.")
            await self._ensure_process()

    async def close(self) -> None:
        """Close stdin and wait boundedly for exit, falling back to kill."""
        async with self._session_lock():
            self._closed = True
            await self._discard()

    @staticmethod
    async def _drain_and_wait(proc):
        # A paused stdout reader can prevent wait() from observing pipe closure,
        # even after kill(). Discard the remaining bytes without buffering a line.
        try:
            while await proc.stdout.read(65536):
                pass
        except OSError:
            pass  # The pipe may already be broken.
        return await proc.wait()

    async def _discard(self):
        proc, self._proc = self._proc, None
        if proc is None:
            return None
        proc.stdin.close()
        try:
            return await asyncio.wait_for(self._drain_and_wait(proc), self._close_timeout)
        except (asyncio.TimeoutError, asyncio.CancelledError) as exc:
            if proc.returncode is None:
                try:
                    proc.kill()
                except ProcessLookupError:
                    pass
            try:
                result = await asyncio.wait_for(self._drain_and_wait(proc), 5)
            except asyncio.TimeoutError:
                # Preserve the original exchange failure or cancellation.
                result = proc.returncode
            if isinstance(exc, asyncio.CancelledError):
                raise
            return result

    async def _exchange(self, proc, encoded):
        # A terminal error may already be buffered when the child exits between commands.
        if proc.returncode is None:
            try:
                proc.stdin.write(encoded)
                await proc.stdin.drain()
            except OSError:
                pass  # Read the terminal envelope or EOF below.
        try:
            raw = await proc.stdout.readline()
        except ValueError:
            raise HotspotResponseTooLargeError("Reply exceeds configured limit.") from None
        if len(raw) > self._max_line_bytes:
            raise HotspotResponseTooLargeError("Reply exceeds configured limit.")
        if not raw.endswith(b"\n"):
            raise HotspotEofError("Owner exited before a complete reply.")
        return self._parse_reply(raw)

    async def request(self, op: str, *, timeout=None, **params) -> dict[str, Any]:
        """Serialize one exchange. After transport failure start a new session explicitly."""
        deadline = self._request_timeout if timeout is None else _validate_positive_float("timeout", timeout)
        try:
            payload = dict(params, v=1, op=op)
            encoded = json.dumps(payload, ensure_ascii=False, allow_nan=False).encode("utf-8")
        except (TypeError, ValueError):
            raise ValueError("Cannot encode WinHotspot request.") from None
        if len(encoded) > 65536:
            raise ValueError("WinHotspot request exceeds 64 KiB.")
        async with self._session_lock():
            if self._closed:
                raise HotspotClosedError("WinHotspotClient is closed.")
            proc = self._proc or await self._ensure_process()
            try:
                data, error = await asyncio.wait_for(self._exchange(proc, encoded + b"\n"), deadline)
            except asyncio.TimeoutError:
                await self._discard()
                raise HotspotTimeoutError("WinHotspot request timed out.") from None
            except (HotspotEofError, OSError):
                rc = await self._discard()
                raise HotspotEofError("Owner exited before replying.", rc) from None
            except BaseException:
                await self._discard()
                raise
            if error:
                if error.code in ("publisher_failed", "cancelled") or proc.returncode is not None:
                    await self._discard()
                raise error
            if op == "stop":
                await self._discard()
            return data

    async def start(
        self,
        ssid: str,
        passphrase: str,
        *,
        limit: Optional[int] = None,
        timeout: Optional[float] = None,
    ) -> dict[str, Any]:
        """Start one owner. Use a positive limit or None for automatic admission."""
        return await self.request(
            "start",
            timeout=timeout,
            ssid=ssid,
            passphrase=passphrase,
            limit=limit,
        )

    async def status(self, *, timeout: Optional[float] = None) -> dict[str, Any]:
        """Refresh a snapshot including connections and offline devices with policies."""
        return await self.request("status", timeout=timeout)

    async def lookup(self, address: str, *, timeout: Optional[float] = None) -> dict[str, Any]:
        """Capture the current client and session ID. Never resolve an old IP for a delayed action."""
        return await self.request("lookup", timeout=timeout, address=address)

    async def wait(
        self,
        after_revision: int,
        timeout_ms: int,
        *,
        timeout: Optional[float] = None,
    ) -> dict[str, Any]:
        """Wait up to timeout_ms for a managed change. Other requests queue behind this one."""
        if timeout is None and _is_int(timeout_ms) and timeout_ms > 0:
            timeout = max(self._request_timeout, min(timeout_ms, 30000) / 1000.0 + 15.0)
        return await self.request(
            "wait",
            timeout=timeout,
            afterRevision=after_revision,
            timeoutMs=timeout_ms,
        )

    async def disconnect(self, session_id: str, *, timeout: Optional[float] = None) -> dict[str, Any]:
        """Close the captured session once. A phone may rejoin immediately."""
        return await self.request("disconnect", timeout=timeout, sessionId=session_id)

    async def block(
        self,
        session_id: str,
        seconds: int,
        *,
        timeout: Optional[float] = None,
    ) -> dict[str, Any]:
        """Close the session and reactively close retries for 1 to 86400 seconds."""
        return await self.request("block", timeout=timeout, sessionId=session_id, seconds=seconds)

    async def schedule(
        self,
        session_id: str,
        grace_seconds: int,
        block_seconds: Optional[int] = None,
        *,
        timeout: Optional[float] = None,
    ) -> dict[str, Any]:
        """Release after grace and optionally block. The schedule follows the device on rejoin."""
        params: dict[str, Any] = {
            "sessionId": session_id,
            "graceSeconds": grace_seconds,
        }
        if block_seconds is not None:
            params["blockSeconds"] = block_seconds
        return await self.request("schedule", timeout=timeout, **params)

    async def reschedule(
        self,
        session_id: str,
        policy_id: str,
        grace_seconds: int,
        block_seconds: Optional[int] = None,
        *,
        timeout: Optional[float] = None,
    ) -> dict[str, Any]:
        """Atomically replace a pending schedule for this session and policy ID."""
        params: dict[str, Any] = {
            "sessionId": session_id,
            "policyId": policy_id,
            "graceSeconds": grace_seconds,
        }
        if block_seconds is not None:
            params["blockSeconds"] = block_seconds
        return await self.request("reschedule", timeout=timeout, **params)

    async def cancel(
        self, device_id: str, policy_id: Optional[str] = None, *, timeout: Optional[float] = None
    ) -> dict[str, Any]:
        """Cancel a schedule or block. Supply policy_id to protect a newer policy."""
        extra = {} if policy_id is None else {"policyId": policy_id}
        return await self.request("cancel", deviceId=device_id, timeout=timeout, **extra)

    async def unblock(
        self, device_id: str, policy_id: Optional[str] = None, *, timeout: Optional[float] = None
    ) -> dict[str, Any]:
        """Clear a policy. Omitting policy_id clears whichever policy is current."""
        extra = {} if policy_id is None else {"policyId": policy_id}
        return await self.request("unblock", deviceId=device_id, timeout=timeout, **extra)

    async def policy(
        self,
        limit: Optional[int],
        *,
        timeout: Optional[float] = None,
    ) -> dict[str, Any]:
        """Change admission without disconnecting clients. None removes the software cap."""
        return await self.request("policy", timeout=timeout, limit=limit)

    async def stop(self, *, timeout: Optional[float] = None) -> dict[str, Any]:
        """Shut down the owner and return its final connectionErrors and closeErrors."""
        return await self.request("stop", timeout=timeout)

    async def join(
        self,
        device: str,
        address: str,
        *,
        timeout: Optional[float] = None,
    ) -> dict[str, Any]:
        """Simulation-only operation: simulate a client connecting."""
        return await self.request("join", timeout=timeout, device=device, address=address)

    async def leave(self, device: str, *, timeout: Optional[float] = None) -> dict[str, Any]:
        """Simulation-only operation: simulate a client disconnecting."""
        return await self.request("leave", timeout=timeout, device=device)

    async def advance(self, seconds: int, *, timeout: Optional[float] = None) -> dict[str, Any]:
        """Simulation-only operation: advance the simulated clock."""
        return await self.request("advance", timeout=timeout, seconds=seconds)

    async def _ensure_process(self) -> asyncio.subprocess.Process:
        if self._proc is not None and self._proc.returncode is None:
            return self._proc
        try:
            proc = await asyncio.create_subprocess_exec(
                str(self._executable),
                *self._args,
                stdin=asyncio.subprocess.PIPE,
                stdout=asyncio.subprocess.PIPE,
                limit=self._max_line_bytes,
            )
        except FileNotFoundError as exc:
            raise HotspotTransportError(
                "WinHotspot.Cli.exe was not found. Install the Windows CLI separately "
                "and pass its full path as executable=."
            ) from exc
        except OSError as exc:
            raise HotspotTransportError(
                f"Failed to start WinHotspot executable '{self._executable}'."
            ) from exc
        self._proc = proc
        return proc

    def _parse_reply(
        self,
        raw: bytes,
    ) -> tuple[Optional[dict[str, Any]], Optional[HotspotRequestError]]:
        try:
            text = raw.decode("utf-8")
        except UnicodeDecodeError as exc:
            raise HotspotProtocolError("WinHotspot emitted invalid UTF-8.") from exc
        try:
            reply = json.loads(text, parse_constant=_reject_constant)
        except json.JSONDecodeError as exc:
            raise HotspotProtocolError("WinHotspot emitted invalid JSON.") from exc

        if not isinstance(reply, dict):
            raise HotspotProtocolError("Expected a JSON object response from WinHotspot.")

        version = reply.get("v")
        if not _is_int(version) or version != 1:
            raise HotspotProtocolError(f"Unsupported WinHotspot protocol version: {version!r}.")

        ok = reply.get("ok")
        if not isinstance(ok, bool):
            raise HotspotProtocolError("WinHotspot response missing boolean 'ok' field.")

        if ok:
            data = reply.get("data")
            if not isinstance(data, dict):
                raise HotspotProtocolError("WinHotspot success response missing object 'data'.")
            return data, None

        err = reply.get("error")
        if not isinstance(err, dict):
            raise HotspotProtocolError("WinHotspot error response missing object 'error'.")
        code = err.get("code")
        if not isinstance(code, str) or not code:
            raise HotspotProtocolError("WinHotspot error response missing 'error.code'.")
        message = err.get("message")
        if not isinstance(message, str):
            raise HotspotProtocolError("Expected a string 'error.message'.")
        exit_code = err.get("exit")
        if not _is_int(exit_code):
            raise HotspotProtocolError("Expected an integer 'error.exit'.")
        reason = err.get("reason")
        return None, HotspotRequestError(code, message, exit_code, reason if isinstance(reason, str) else None)
