"""读取 Project Bunny DX12 游戏状态或一键执行 FrameAnalysis 抓帧。

默认直接调用本机自动定位的 pbmm.exe（纯命名管道通信，无需 Project Bunny 源码仓库）；
也可传入 --mcp-script 使用源码仓库中的 dx12-mcp.py。
"""

import argparse
from importlib.util import module_from_spec, spec_from_file_location
import json
from pathlib import Path
import subprocess
import sys
import time

from pbmm_locate import locate as locate_pbmm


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
                    "请先执行 `pbmm capture-mode on --json`（自动 UAC 提权写入 d3dx.ini），"
                    "并请用户重启游戏、显示目标角色后再抓帧。"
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
    parser.add_argument("command", choices=("status", "metadata", "capture"))
    parser.add_argument("--mcp-script", type=Path, help="可选：Project Bunny 源码目录中的 scripts/dx12-mcp.py（省略时自动走 pbmm 原生管道）")
    parser.add_argument("--game", type=Path, help="可选：显式指定游戏目录（透传给 pbmm）")
    parser.add_argument("--pid", type=int, help="可选：仅 --mcp-script 模式使用")
    parser.add_argument("--timeout", type=float, default=35.0, help="等待抓帧完成超时秒数（默认 35）")
    args = parser.parse_args()
    try:
        if args.mcp_script:
            result = collect_via_mcp(args.mcp_script.resolve(), args.command, args.pid, timeout=args.timeout)
        else:
            result = collect_via_pbmm(args.command, timeout=args.timeout, game_dir=args.game)
        print(json.dumps(result, ensure_ascii=False, indent=2))
    except (OSError, ValueError, ImportError, TimeoutError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
