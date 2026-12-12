"""读取 Project Bunny DX12 游戏状态、执行运行时蒙皮探针（skin-probe）或 FrameAnalysis 抓帧。

- `skin-probe`：纯命名管道直连运行中的 DX12 游戏进程，无需重启游戏、无需 UAC、兼容 descriptor_native_palette_views=1。
- `status` / `metadata` / `capture`：默认调用本机自动定位的 pbmm.exe，也可传入 --mcp-script 使用源码仓库中的 dx12-mcp.py。
"""

import argparse
import ctypes
from ctypes import wintypes
from importlib.util import module_from_spec, spec_from_file_location
import json
import os
from pathlib import Path
import subprocess
import sys
import time

from pbmm_locate import locate as locate_pbmm

DX12_PIPE_PREFIX = "ProjectBunny-DX12-"


class _NativeDx12Pipe:
    """零依赖 Windows 命名管道客户端（与 Project Bunny DX12Mcp 协议一致）。"""

    def __init__(self, pid):
        self.pid = int(pid)
        self.handle = None
        self.api = ctypes.WinDLL("kernel32", use_last_error=True)
        ptr = ctypes.c_void_p
        dword_out = ctypes.POINTER(wintypes.DWORD)
        self._bind("CreateFileW", wintypes.HANDLE, wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                   ptr, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE)
        self._bind("GetNamedPipeServerProcessId", wintypes.BOOL, wintypes.HANDLE, dword_out)
        self._bind("SetNamedPipeHandleState", wintypes.BOOL, wintypes.HANDLE, dword_out, ptr, ptr)
        self._bind("PeekNamedPipe", wintypes.BOOL, wintypes.HANDLE, ptr, wintypes.DWORD, ptr, dword_out, ptr)
        for name in ("ReadFile", "WriteFile"):
            self._bind(name, wintypes.BOOL, wintypes.HANDLE, ptr, wintypes.DWORD, dword_out, ptr)
        self._bind("CloseHandle", wintypes.BOOL, wintypes.HANDLE)

    def _bind(self, name, output, *inputs):
        fn = getattr(self.api, name)
        fn.argtypes = inputs
        fn.restype = output

    def close(self):
        if self.handle is not None:
            self.api.CloseHandle(self.handle)
            self.handle = None

    def connect(self):
        name = "\\\\.\\pipe\\" + DX12_PIPE_PREFIX + str(self.pid)
        deadline = time.monotonic() + 3.0
        while True:
            handle = self.api.CreateFileW(name, 0xC0000000, 0, None, 3, 0, None)
            if handle != ctypes.c_void_p(-1).value:
                break
            code = ctypes.get_last_error()
            if code != 231 or time.monotonic() >= deadline:
                raise OSError(f"无法连接 DX12 MCP 管道 PID {self.pid}（Win32 {code}），请确认 d3dx.ini 已开启 mcp_enabled = 1 且游戏正在渲染。")
            time.sleep(0.03)
        self.handle = handle
        peer = wintypes.DWORD()
        mode = wintypes.DWORD(2)  # PIPE_READMODE_MESSAGE
        if (not self.api.GetNamedPipeServerProcessId(handle, ctypes.byref(peer))
                or peer.value != self.pid
                or not self.api.SetNamedPipeHandleState(handle, ctypes.byref(mode), None, None)):
            self.close()
            raise OSError("DX12 MCP 命名管道校验失败。")

    def request(self, *fields, timeout=10.0):
        parts = [str(f) for f in fields]
        if any(any(ch in part for ch in "\t\r\n\0") for part in parts):
            raise ValueError("管道命令参数不能包含制表符或换行符。")
        data = "\t".join(parts).encode("utf-8")
        if len(data) > 4096:
            raise ValueError("管道命令超过 4096 字节上限。")
        if self.handle is None:
            self.connect()
        count = wintypes.DWORD()
        req = ctypes.create_string_buffer(data)
        if not self.api.WriteFile(self.handle, req, len(data), ctypes.byref(count), None) or count.value != len(data):
            code = ctypes.get_last_error()
            self.close()
            raise OSError(f"DX12 MCP 管道写入失败（Win32 {code}）。")
        deadline = time.monotonic() + timeout
        while True:
            if not self.api.PeekNamedPipe(self.handle, None, 0, None, ctypes.byref(count), None):
                code = ctypes.get_last_error()
                self.close()
                raise OSError(f"DX12 MCP 管道断开（Win32 {code}）。")
            if count.value:
                break
            if time.monotonic() >= deadline:
                self.close()
                raise TimeoutError("等待 DX12 MCP 管道响应超时。")
            time.sleep(0.005)
        buf = ctypes.create_string_buffer(65536)
        if not self.api.ReadFile(self.handle, buf, len(buf), ctypes.byref(count), None):
            code = ctypes.get_last_error()
            self.close()
            raise OSError(f"DX12 MCP 管道读取失败（Win32 {code}）。")
        result = json.loads(buf.raw[:count.value].decode("utf-8"))
        if isinstance(result, dict) and "error" in result:
            raise ValueError(result["error"])
        return result


def _discover_dx12_pids():
    pids = []
    try:
        entries = os.listdir(r"\\.\pipe")
    except OSError:
        entries = []
    for name in entries:
        if name.startswith(DX12_PIPE_PREFIX):
            suffix = name[len(DX12_PIPE_PREFIX):]
            if suffix.isdigit():
                pids.append(int(suffix))
    return sorted(set(pids))


def _request_with_retry(pipe, *args, retries=6, delay=0.4, **kwargs):
    last_err = None
    for attempt in range(retries):
        try:
            return pipe.request(*args, **kwargs)
        except Exception as exc:
            last_err = exc
            if "Win32 231" in str(exc) and attempt + 1 < retries:
                time.sleep(delay)
                continue
            raise
    raise last_err


def _read_stage_gates(pipe):
    try:
        gates = _request_with_retry(pipe, "STAGE_GATES", timeout=5)
    except Exception:
        return None
    items = {it.get("key"): it for it in gates.get("items", []) if isinstance(it, dict)}
    native_palette = items.get("descriptor_native_palette_views", {})
    history = items.get("descriptor_history", {})
    return {
        "native_palette_views_requested": native_palette.get("requested"),
        "native_palette_views_effective": native_palette.get("effective"),
        "descriptor_history_effective": history.get("effective"),
        "frame_capture_ready": bool(history.get("effective")),
    }


def _collect_skin_probe_from_pipe(pipe, frames=2, timeout=20.0):
    arm = _request_with_retry(pipe, "SKIN_PROBE_ARM", int(frames), timeout=10)
    probe_id = arm.get("probe_id", 0)
    end = time.monotonic() + timeout
    status = arm
    while status.get("state") != "ready":
        if time.monotonic() >= end:
            raise TimeoutError(f"等待运行时蒙皮探针完成超时（当前状态：{status}），请确认游戏画面正在渲染。")
        time.sleep(0.05)
        status = _request_with_retry(pipe, "SKIN_PROBE_STATUS", timeout=5)

    def fetch_section(section):
        items = []
        offset = 0
        while True:
            page = _request_with_retry(pipe, "SKIN_PROBE_RESULTS", probe_id, section, offset, timeout=10)
            batch = page.get("items") or []
            items.extend(batch)
            next_offset = page.get("next_offset", len(items))
            total = page.get("total", len(items))
            if next_offset >= total or next_offset <= offset:
                break
            offset = next_offset
        return items

    preskins = fetch_section("preskins")
    draws = fetch_section("draws")
    shaders = fetch_section("shaders")
    shader_layouts = {item["hash"]: item for item in shaders if isinstance(item, dict) and item.get("hash")}
    return {
        "schema": "projectbunny.dx12.skin_probe.v1",
        "probe_id": probe_id,
        "status": status,
        "preskins": preskins,
        "draws": draws,
        "shader_layouts": shader_layouts,
    }


def collect_skin_probe(pid=None, frames=2, timeout=20.0, mcp=None):
    if mcp:
        sys.path.insert(0, str(mcp.parent))
        spec = spec_from_file_location("project_bunny_dx12_mcp", mcp)
        module = module_from_spec(spec)
        spec.loader.exec_module(module)
        bridge = module.Dx12Bridge(None, Path.cwd())
        try:
            pids = bridge.discover()["pids"]
            if pid is None and len(pids) == 1:
                pid = pids[0]
            if pid not in pids:
                raise ValueError(f"请选择一个存在的 DX12 游戏 PID，发现 {pids}")
            pipe = module.Dx12Pipe(pid, bridge.process_query.target)
            try:
                return _collect_skin_probe_from_pipe(pipe, frames=frames, timeout=timeout)
            finally:
                pipe.close()
        finally:
            bridge.close()

    pids = _discover_dx12_pids()
    if pid is None:
        if len(pids) == 1:
            pid = pids[0]
        elif not pids:
            raise ValueError("未发现运行中的 Project Bunny DX12 游戏管道（请确认游戏已启动且 d3dx.ini 开启 mcp_enabled = 1）。")
        else:
            raise ValueError(f"发现多个 DX12 游戏进程，请用 --pid 指定：{pids}")
    pipe = _NativeDx12Pipe(pid)
    try:
        return _collect_skin_probe_from_pipe(pipe, frames=frames, timeout=timeout)
    finally:
        pipe.close()


def collect_via_pbmm(command, timeout=35.0, game_dir=None):
    pbmm = locate_pbmm("cli")
    if command == "status":
        cmd = [str(pbmm), "capture-mode", "status", "--json"]
    else:
        cmd = [str(pbmm), "capture", "--timeout", str(int(timeout)), "--json"]
        if command == "metadata":
            cmd.append("--metadata")
    if game_dir:
        cmd.extend(["--game", str(game_dir)])

    proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    stdout = (proc.stdout or "").strip()
    stderr = (proc.stderr or "").strip()
    if proc.returncode != 0:
        if stdout:
            try:
                data = json.loads(stdout)
                raise ValueError(data.get("message") or stdout)
            except json.JSONDecodeError:
                pass
        raise ValueError(stderr or stdout or f"pbmm 执行失败（退出码 {proc.returncode}）")
    return json.loads(stdout)


def collect_via_mcp(mcp, command, pid, timeout=35.0):
    sys.path.insert(0, str(mcp.parent))
    spec = spec_from_file_location("project_bunny_dx12_mcp", mcp)
    module = module_from_spec(spec)
    spec.loader.exec_module(module)
    bridge = module.Dx12Bridge(None, Path.cwd())
    try:
        pids = bridge.discover()["pids"]
        if pid is None and len(pids) == 1:
            pid = pids[0]
        if pid not in pids:
            raise ValueError(f"请选择一个存在的 DX12 游戏 PID，发现 {pids}")
        pipe = module.Dx12Pipe(pid, bridge.process_query.target)
        try:
            gate_info = _read_stage_gates(pipe)
            if command == "status":
                st = _request_with_retry(pipe, "STATUS", timeout=5)
                if gate_info is not None:
                    st["stage_gates"] = gate_info
                return st

            if gate_info is not None and not gate_info["frame_capture_ready"]:
                raise ValueError(
                    "当前游戏进程未启用描述符历史追踪（descriptor_native_palette_views=1 在启动时生效，无法热重载关闭）。"
                    "若仅需获取几何/蒙皮与 PS 静态 SRV 布局，请改用免重启命令 `skin-probe`；"
                    "若确实需要导出 DDS 贴图，请先执行 `pbmm capture-mode on --json` 并重启游戏。"
                )

            hunt = _request_with_retry(pipe, "HUNTING", timeout=5)
            if not hunt.get("enabled"):
                _request_with_retry(pipe, "KEY", "toggle_hunting", "tap", 0, 0, timeout=15)
                time.sleep(0.4)
                hunt = _request_with_retry(pipe, "HUNTING", timeout=5)
                if not hunt.get("enabled"):
                    raise ValueError("自动开启 Hunting 失败，请确认 d3dx.ini 已配置 [Hunting] hunting = 2。")

            metadata_only = (command == "metadata")
            bridge.capture(pipe, metadata_only=metadata_only)
            end = time.monotonic() + timeout
            while time.monotonic() < end:
                status = bridge.capture_status(pipe)
                if status["state"] == "ready":
                    return status
                if status["state"] in ("cancelled", "error"):
                    raise ValueError(f"当前帧采集未完成：{status}")
                time.sleep(0.25)
            raise TimeoutError(f"在 {timeout:.0f}s 内尚未获得已完成的抓帧状态，请先检查游戏画面是否正在渲染。")
        finally:
            pipe.close()
    finally:
        bridge.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("status", "metadata", "capture", "skin-probe"))
    parser.add_argument("--mcp-script", type=Path, help="可选：Project Bunny 源码目录中的 scripts/dx12-mcp.py")
    parser.add_argument("--game", type=Path, help="可选：显式指定游戏目录（透传给 pbmm）")
    parser.add_argument("--pid", type=int, help="可选：指定目标 DX12 游戏进程 PID")
    parser.add_argument("--frames", type=int, default=2, help="skin-probe 采样帧数（1-8，默认 2）")
    parser.add_argument("--out", type=Path, help="可选：将采集结果写入 JSON 文件，标准输出仅打印摘要")
    parser.add_argument("--timeout", type=float, default=35.0, help="等待采集完成超时秒数（默认 35）")
    args = parser.parse_args()
    try:
        if args.command == "skin-probe":
            result = collect_skin_probe(
                pid=args.pid,
                frames=args.frames,
                timeout=args.timeout,
                mcp=args.mcp_script.resolve() if args.mcp_script else None,
            )
        elif args.mcp_script:
            result = collect_via_mcp(args.mcp_script.resolve(), args.command, args.pid, timeout=args.timeout)
        else:
            result = collect_via_pbmm(args.command, timeout=args.timeout, game_dir=args.game)

        if args.out:
            args.out.parent.mkdir(parents=True, exist_ok=True)
            args.out.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
            summary = {
                "out": str(args.out.resolve()),
                "schema": result.get("schema"),
                "status": result.get("status"),
                "preskin_count": len(result.get("preskins", [])) if "preskins" in result else None,
                "draw_count": len(result.get("draws", [])) if "draws" in result else None,
                "shader_layout_count": len(result.get("shader_layouts", {})) if "shader_layouts" in result else None,
            }
            print(json.dumps(summary, ensure_ascii=False, indent=2))
        else:
            print(json.dumps(result, ensure_ascii=False, indent=2))
    except (OSError, ValueError, ImportError, TimeoutError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
