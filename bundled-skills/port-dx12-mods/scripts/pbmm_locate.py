"""自动定位当前机器上的 Project Bunny DX12 Mod 管理器（pbmm.exe / ProjectBunnyModManager.exe）。

查找优先级：
1. 环境变量：PBMM_EXE / PROJECT_BUNNY_MANAGER_EXE / PROJECT_BUNNY_MANAGER_DIR
2. 系统/用户 PATH（shutil.which）
3. 管理器运行态登记文件：%LOCALAPPDATA%\\DX12ModManager\\runtime.json
4. 相对技能目录向上回溯（当技能位于 bundled-skills\\port-dx12-mods 时直接命中同级发布目录）
"""

import argparse
import json
import os
from pathlib import Path
import shutil


def _runtime_json_path() -> Path:
    local = os.environ.get("LOCALAPPDATA")
    base = Path(local) if local else Path.home() / "AppData" / "Local"
    return base / "DX12ModManager" / "runtime.json"


def locate(target: str = "cli") -> Path:
    if target not in ("cli", "gui"):
        raise ValueError("target 必须为 cli 或 gui")

    exe_name = "pbmm.exe" if target == "cli" else "ProjectBunnyModManager.exe"
    env_exe_var = "PBMM_EXE" if target == "cli" else "PROJECT_BUNNY_MANAGER_EXE"
    json_key = "cliExePath" if target == "cli" else "managerExePath"

    candidates: list[Path] = []

    # 1. Explicit env overrides
    env_exe = os.environ.get(env_exe_var, "").strip().strip('"')
    if env_exe:
        candidates.append(Path(env_exe))
    env_dir = os.environ.get("PROJECT_BUNNY_MANAGER_DIR", "").strip().strip('"')
    if env_dir:
        candidates.append(Path(env_dir) / exe_name)

    # 2. PATH lookup
    which_hit = shutil.which(exe_name) or (shutil.which("pbmm") if target == "cli" else None)
    if which_hit:
        candidates.append(Path(which_hit))

    # 3. %LOCALAPPDATA%\DX12ModManager\runtime.json
    runtime_file = _runtime_json_path()
    if runtime_file.is_file():
        try:
            data = json.loads(runtime_file.read_text(encoding="utf-8-sig"))
            if isinstance(data, dict):
                if data.get(json_key):
                    candidates.append(Path(str(data[json_key])))
                if data.get("installDirectory"):
                    candidates.append(Path(str(data["installDirectory"])) / exe_name)
        except (OSError, ValueError):
            pass

    # 4. Walk parents from this script (supports bundled-skills\port-dx12-mods\scripts\)
    here = Path(__file__).resolve()
    for parent in here.parents:
        candidates.append(parent / exe_name)
        candidates.append(parent / "publish" / exe_name)

    seen = set()
    for path in candidates:
        try:
            resolved = path.resolve()
        except OSError:
            continue
        key = str(resolved).casefold()
        if key in seen:
            continue
        seen.add(key)
        if resolved.is_file():
            return resolved

    raise FileNotFoundError(
        f"未找到 {exe_name}。请先运行一次 ProjectBunnyModManager.exe（会自动登记路径至 {_runtime_json_path()}），"
        f"或在管理器「设置」页点击「加入用户 PATH」，或设置环境变量 {env_exe_var}。"
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("target", nargs="?", choices=("cli", "gui"), default="cli")
    args = parser.parse_args()
    try:
        print(locate(args.target))
    except (OSError, ValueError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
