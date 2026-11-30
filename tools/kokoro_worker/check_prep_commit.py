"""Fail if a prep worker's private commit grows on repeated requests.

The venv python.exe is a launcher. Commit is read from the child interpreter
(the process in the tree with the largest private bytes), which is what Task
Manager shows as Commit size.

The first request may load the model. Growth is measured after that. A hard
load failure must exit the worker and leave an error on stderr; staying alive
and adding commit on every request is the leak.

Run with the preprocess venv:
  %LOCALAPPDATA%\\ItTalksTTS\\preprocess\\venv\\Scripts\\python.exe check_prep_commit.py
"""
from __future__ import annotations

import json
import os
import queue
import subprocess
import sys
import threading
import time
import ctypes
from ctypes import wintypes

GROWTH_LIMIT = 128 * 1024 * 1024
EXTRA_REQUESTS = 3
REQUEST_TIMEOUT_S = 180

ROOT = os.path.dirname(os.path.abspath(__file__))
WORKER = os.path.join(ROOT, "prep_worker.py")
PY = os.environ.get(
    "ITTALKS_PREP_PYTHON",
    os.path.join(
        os.environ.get("LOCALAPPDATA", ""),
        "ItTalksTTS",
        "preprocess",
        "venv",
        "Scripts",
        "python.exe",
    ),
)
MODEL = os.environ.get(
    "ITTALKS_PREP_MODEL",
    os.path.join(
        os.environ.get("LOCALAPPDATA", ""),
        "ItTalksTTS",
        "preprocess",
        "models",
        "Llama-3.2-3B-Instruct-Q4_K_M.gguf",
    ),
)

kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
psapi = ctypes.WinDLL("psapi", use_last_error=True)
TH32CS_SNAPPROCESS = 0x00000002


class PROCESSENTRY32W(ctypes.Structure):
    _fields_ = [
        ("dwSize", wintypes.DWORD),
        ("cntUsage", wintypes.DWORD),
        ("th32ProcessID", wintypes.DWORD),
        ("th32DefaultHeapID", ctypes.c_void_p),
        ("th32ModuleID", wintypes.DWORD),
        ("cntThreads", wintypes.DWORD),
        ("th32ParentProcessID", wintypes.DWORD),
        ("pcPriClassBase", ctypes.c_long),
        ("dwFlags", wintypes.DWORD),
        ("szExeFile", wintypes.WCHAR * 260),
    ]


class PROCESS_MEMORY_COUNTERS_EX(ctypes.Structure):
    _fields_ = [
        ("cb", wintypes.DWORD),
        ("PageFaultCount", wintypes.DWORD),
        ("PeakWorkingSetSize", ctypes.c_size_t),
        ("WorkingSetSize", ctypes.c_size_t),
        ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
        ("QuotaPagedPoolUsage", ctypes.c_size_t),
        ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
        ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
        ("PagefileUsage", ctypes.c_size_t),
        ("PeakPagefileUsage", ctypes.c_size_t),
        ("PrivateUsage", ctypes.c_size_t),
    ]


def _snapshot() -> list[tuple[int, int]]:
    snap = kernel32.CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0)
    if snap in (-1, ctypes.c_void_p(-1).value):
        return []
    try:
        entry = PROCESSENTRY32W()
        entry.dwSize = ctypes.sizeof(entry)
        rows = []
        ok = kernel32.Process32FirstW(snap, ctypes.byref(entry))
        while ok:
            rows.append((int(entry.th32ProcessID), int(entry.th32ParentProcessID)))
            ok = kernel32.Process32NextW(snap, ctypes.byref(entry))
        return rows
    finally:
        kernel32.CloseHandle(snap)


def descendants(root: int) -> list[int]:
    children: dict[int, list[int]] = {}
    for pid, parent in _snapshot():
        children.setdefault(parent, []).append(pid)
    found = []
    stack = [root]
    seen = set()
    while stack:
        pid = stack.pop()
        if pid in seen:
            continue
        seen.add(pid)
        found.append(pid)
        stack.extend(children.get(pid, []))
    return found


def private_bytes(pid: int) -> int | None:
    handle = kernel32.OpenProcess(0x0400 | 0x0010, False, pid)
    if not handle:
        return None
    try:
        counters = PROCESS_MEMORY_COUNTERS_EX()
        counters.cb = ctypes.sizeof(counters)
        psapi.GetProcessMemoryInfo.argtypes = [
            wintypes.HANDLE,
            ctypes.POINTER(PROCESS_MEMORY_COUNTERS_EX),
            wintypes.DWORD,
        ]
        psapi.GetProcessMemoryInfo.restype = wintypes.BOOL
        if not psapi.GetProcessMemoryInfo(handle, ctypes.byref(counters), counters.cb):
            return None
        return int(counters.PrivateUsage)
    finally:
        kernel32.CloseHandle(handle)


def heaviest(root: int) -> tuple[int, int] | None:
    best = None
    for pid in descendants(root):
        size = private_bytes(pid)
        if size is None:
            continue
        if best is None or size > best[1]:
            best = (pid, size)
    return best


def gb(n: int) -> str:
    return f"{n / (1024 ** 3):.3f} GB"


def main() -> int:
    if not os.path.isfile(PY):
        print(f"missing python: {PY}", file=sys.stderr)
        return 2
    if not os.path.isfile(MODEL):
        print(f"missing model: {MODEL}", file=sys.stderr)
        return 2

    env = os.environ.copy()
    for key in list(env):
        if key.upper().startswith("OLLAMA"):
            env.pop(key, None)
    env["ITTALKS_PREP_MODEL"] = MODEL
    env["ITTALKS_PREP_NCTX"] = "4096"
    env["PYTHONUNBUFFERED"] = "1"

    proc = subprocess.Popen(
        [PY, "-u", WORKER],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        env=env,
    )
    assert proc.stdin and proc.stdout and proc.stderr
    out_q: queue.Queue[bytes] = queue.Queue()
    err_lines: list[str] = []

    def read_out() -> None:
        while True:
            line = proc.stdout.readline()
            if not line:
                break
            out_q.put(line)

    def read_err() -> None:
        while True:
            line = proc.stderr.readline()
            if not line:
                break
            err_lines.append(line.decode("utf-8", "replace").rstrip())

    threading.Thread(target=read_out, daemon=True).start()
    threading.Thread(target=read_err, daemon=True).start()

    text = "There are 23 items in C:\\src\\app\\playback.cs."

    def request(index: int) -> dict | None:
        payload = json.dumps({"id": index, "cmd": "prep", "text": text}) + "\n"
        try:
            proc.stdin.write(payload.encode())
            proc.stdin.flush()
        except OSError as exc:
            print(f"request {index} write failed: {exc}")
            return None
        try:
            raw = out_q.get(timeout=REQUEST_TIMEOUT_S)
        except queue.Empty:
            print(f"request {index} timed out")
            return None
        reply = json.loads(raw.decode("utf-8", "replace"))
        body = (reply.get("text") or "")[:120].replace("\n", " ")
        print(f"request {index} ok={reply.get('ok')} fatal={reply.get('fatal')} text={body!r}")
        return reply

    def stop() -> None:
        subprocess.run(
            ["taskkill", "/F", "/T", "/PID", str(proc.pid)],
            capture_output=True,
            text=True,
        )
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            pass

    baseline_pid = None
    baseline = None
    try:
        first = request(1)
        if first is None:
            print("no reply to the first request")
            if not any(err_lines):
                print("worker produced no stderr")
                return 1
            print("stderr:", " | ".join(err_lines[-8:]))
            return 1
        time.sleep(0.3)
        if proc.poll() is not None:
            err = "\n".join(err_lines).strip()
            if not err:
                print(f"worker exited {proc.returncode} with no stderr")
                return 1
            print(f"worker exited {proc.returncode} after a load failure")
            print(err.splitlines()[-1])
            return 0

        heavy = heaviest(proc.pid)
        if heavy is None:
            print("could not read the worker's private commit")
            return 1
        baseline_pid, baseline = heavy
        print(f"after first request pid={baseline_pid} private={gb(baseline)}")

        for n in range(2, 2 + EXTRA_REQUESTS):
            reply = request(n)
            if reply is None or proc.poll() is not None:
                err = "\n".join(err_lines).strip()
                if err:
                    print(f"worker died on request {n}: {err.splitlines()[-1]}")
                    return 0
                print(f"worker died on request {n} with no stderr")
                return 1
            current = private_bytes(baseline_pid)
            if current is None:
                print(f"interpreter pid {baseline_pid} disappeared")
                return 1
            growth = current - baseline
            print(f"after request {n} private={gb(current)} growth={growth / (1024 ** 2):.1f} MB")
            if growth > GROWTH_LIMIT:
                print(f"commit grew {growth / (1024 ** 2):.1f} MB after the first request (limit 128 MB)")
                return 1
        print("commit stayed within 128 MB of the post-load baseline")
        return 0
    finally:
        stop()


if __name__ == "__main__":
    sys.exit(main())
