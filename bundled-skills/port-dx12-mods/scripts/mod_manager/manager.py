"""从 DX12 ZIP 安装 Mod，通过独立的 Project Bunny Include 管理启停（含反斜杠规范化与同角色冲突互斥保护）。"""

import argparse
from dataclasses import dataclass
import hashlib
import json
import msvcrt
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import subprocess
import tempfile
from uuid import uuid4
from zipfile import BadZipFile, ZipFile

from hot_reload import reload_game


HERE = Path(__file__).resolve().parent
DEFAULT_GAME = Path(os.environ.get("DX12_GAME_DIR", ""))
GAME_EXE = "ZenlessZoneZero.exe"
STORE = "DX12ModManager"
LEGACY = "port.ini"
MANUAL_PREFIX = "manual:"
FORMAT = "project-bunny-dx12"
PACKAGE_MANIFEST = "dx12-mod.json"
INSTALL_RECORD = ".package.json"
CATALOG = HERE / "角色目录.json"
UNCATEGORIZED = "未分类"
ID_PATTERN = re.compile(r"[a-z0-9][a-z0-9_-]{0,63}")
SECTION = re.compile(rb"^[ \t]*(?:\xef\xbb\xbf)?\[([^\]\r\n]+)\][ \t]*(?=\r?$)", re.M)
INCLUDE = re.compile(rb'^[ \t]*include[ \t]*=[ \t]*(?:"([^"\r\n]+)"|([^;\r\n]+?))[ \t]*(?:;[^\r\n]*)?(?:\r?\n|$)', re.M | re.I)
DX12_MARKER = re.compile(
    rb"(?mi)^[ \t]*(?:shader_model[ \t]*=[ \t]*[a-z]+_6_\d|cs_hash[ \t]*=|match_cs_t\d+_hash[ \t]*=|"
    rb"cs_preskin_command_list[ \t]*=|cs_palette_srv_slot[ \t]*=|compute_scope[ \t]*=|compute_full_write[ \t]*=)|\bps_srv_format\("
)
V3_PRESKIN_MARKER = re.compile(rb"(?mi)^[ \t]*(?:cs_preskin_command_list|cs_palette_srv_slot)[ \t]*=")
NATIVE_PALETTE_GATE = re.compile(rb"(?mi)^[ \t]*descriptor_native_palette_views[ \t]*=[ \t]*1(?:\s*(?:;.*)?)$")
FILE_REF = re.compile(r"(?mi)^[ \t]*(include(?:_recursive)?|filename|[vphdgcs]s)[ \t]*=[ \t]*([^;\r\n]+)")
OVERRIDE_SECTION_RE = re.compile(r"(?ms)^\[[ \t]*(TextureOverride[^\]\r\n]*)\]\s*\r?\n(.*?)(?=^\[|\Z)", re.I)
TARGET_HASH_RE = re.compile(r"(?mi)^[ \t]*(?:hash|match_cs_t0_hash)[ \t]*=[ \t]*([0-9a-f]{8,16})\b")
ASSET_TYPES = {".ini", ".buf", ".bin", ".ib", ".vb", ".vb0", ".vb1", ".vb2", ".vb3", ".fmt", ".raw", ".dat",
               ".dds", ".hlsl", ".hlsli", ".cso", ".dxil", ".dxbc", ".png", ".jpg", ".jpeg", ".tga", ".bmp",
               ".md", ".txt", ".json", ".tsv", ".csv"}


@dataclass(frozen=True)
class Mod:
    id: str
    name: str
    include: str
    enabled: bool
    character: str
    entry_hash: str


def character_catalog():
    return json.loads(CATALOG.read_text(encoding="utf-8")) if CATALOG.is_file() else {}


def character_file(game):
    local = Path(os.environ.get("LOCALAPPDATA", Path.home() / "AppData" / "Local"))
    key = digest(os.path.normcase(str(game)).encode("utf-8"))[:24]
    return local / STORE / f"{key}-characters.json"


def character_overrides(game):
    path = character_file(game)
    return json.loads(path.read_text(encoding="utf-8")) if path.is_file() else {}


def character_key(identifier, entry_hash):
    if identifier == LEGACY or identifier.startswith(MANUAL_PREFIX):
        return f"{identifier}:{entry_hash}"
    return identifier


def set_character(game, mod, character):
    character = character.strip()
    if len(character) > 60 or any(ord(char) < 32 for char in character):
        raise ValueError("角色名称最多 60 个字符。")
    path = character_file(game)
    values = character_overrides(game)
    key = character_key(mod.id, mod.entry_hash)
    if character:
        values[key] = character
    else:
        values.pop(key, None)
    path.parent.mkdir(parents=True, exist_ok=True)
    replace_file(path, json.dumps(values, ensure_ascii=False, indent=2).encode("utf-8"))


def validate_game(path):
    game = path.resolve()
    if not (game / GAME_EXE).is_file():
        raise ValueError(f"所选目录里找不到 {GAME_EXE}。")
    if not (game / "d3dx.ini").is_file() or not (game / "d3d12.dll").is_file():
        raise ValueError("游戏目录需要先安装 Project Bunny DX12。管理器使用现有加载器。")
    return game


def game_pids():
    tasklist = Path(os.environ["SystemRoot"]) / "System32" / "tasklist.exe"
    output = subprocess.check_output(
        [str(tasklist), "/FI", f"IMAGENAME eq {GAME_EXE}", "/FO", "CSV", "/NH"],
        creationflags=subprocess.CREATE_NO_WINDOW,
    )
    pattern = rb'"' + re.escape(GAME_EXE.encode()) + rb'","(\d+)"'
    return [int(pid) for pid in re.findall(pattern, output, re.I)]


def require_closed_game():
    if game_pids():
        raise ValueError("请先完全退出《绝区零》，再安装或切换 Mod。")


def includes(data):
    headers = list(SECTION.finditer(data))
    for index, header in enumerate(headers):
        if header[1].strip().lower() == b"include":
            start = header.end()
            end = headers[index + 1].start() if index + 1 < len(headers) else len(data)
            return start, end, list(INCLUDE.finditer(data[start:end]))
    return None, None, []


def normalize_include_str(text):
    return text.strip().replace("\\", "/").removeprefix("./").casefold()


def windows_include_str(text):
    """Project Bunny DX12 的 PathRemoveFileSpecW 仅识别反斜杠 '\\'，写入 d3dx.ini 必须统一为反斜杠。"""
    cleaned = text.strip().replace("/", "\\")
    while cleaned.startswith(".\\"):
        cleaned = cleaned[2:]
    return cleaned


def include_key(value):
    return normalize_include_str(value.decode("utf-8", errors="replace"))


def raw_include_paths(data):
    return [(line[1] or line[2]).decode("utf-8", errors="replace").strip() for line in includes(data)[2]]


def active_includes(data):
    return {include_key(line[1] or line[2]) for line in includes(data)[2]}


def normalize_include_slashes(data):
    """将 [Include] 段内历史遗留的正斜杠 '/' 统一修正为 Windows 反斜杠 '\\'。"""
    start, end, _ = includes(data)
    if start is None:
        return data
    block = data[start:end]

    def fix_line(match):
        raw = (match[1] or match[2]).decode("utf-8", errors="replace").strip()
        fixed = windows_include_str(raw)
        if fixed == raw:
            return match[0]
        full = match[0]
        return full.replace((match[1] or match[2]), fixed.encode("utf-8"), 1)

    return data[:start] + INCLUDE.sub(fix_line, block) + data[end:]


def change_include(data, name, enabled):
    data = normalize_include_slashes(data)
    start, end, _ = includes(data)
    new_line = b"\r\n" if b"\r\n" in data else b"\n"
    if start is None:
        if not enabled:
            return data
        data = data.rstrip(b"\r\n") + new_line * 2 + b"[Include]" + new_line
        start, end, _ = includes(data)
    block = data[start:end]
    key = normalize_include_str(name)
    win_name = windows_include_str(name)

    def replace_existing(match):
        return b"" if include_key(match[1] or match[2]) == key else match[0]

    if enabled:
        if key in active_includes(data):
            return data
        line = b"include = " + win_name.encode("utf-8")
        block = new_line + line + (block or new_line)
    else:
        block = INCLUDE.sub(replace_existing, block)
    return data[:start] + block + data[end:]


def extract_override_targets(ini_bytes):
    """提取 INI 中 TextureOverride 绑定的目标哈希（IB hash / match_cs_t0_hash），用于跨配置冲突检测。"""
    text = ini_bytes.decode("utf-8-sig", errors="replace")
    targets = set()
    for _, body in OVERRIDE_SECTION_RE.findall(text):
        for match in TARGET_HASH_RE.finditer(body):
            h = match.group(1).lower()
            if h != "deadbeef":
                targets.add(h)
    return targets


def member_path(value):
    normalized = value.replace("\\", "/")
    parts = normalized.rstrip("/").split("/")
    for part in parts:
        stem = part.split(".", 1)[0].upper()
        if (not part or part in (".", "..") or part.endswith((" ", "."))
                or re.search(r'[\x00-\x1f<>:"|?*]', part)
                or re.fullmatch(r"CON|PRN|AUX|NUL|(?:COM|LPT)[1-9¹²³]", stem)):
            raise ValueError(f"ZIP 内的路径不安全或无法在 Windows 使用：{value}")
    return PurePosixPath(*parts)


def list_mods(game):
    main = (game / "d3dx.ini").read_bytes()
    active = active_includes(main)
    mods = []
    seen_include_keys = set()
    included_hashes = set()
    catalog = character_catalog()
    overrides = character_overrides(game)

    for path in sorted((game / STORE / "mods").glob(f"*/{INSTALL_RECORD}")):
        record = json.loads(path.read_text(encoding="utf-8"))
        entry = member_path(record["entry"])
        ini = path.parent / entry
        if not ini.is_file() or not ID_PATTERN.fullmatch(path.parent.name):
            continue
        relative = windows_include_str(os.fspath(ini.relative_to(game)))
        norm_rel = normalize_include_str(relative)
        seen_include_keys.add(norm_rel)
        identifier = path.parent.name
        entry_hash = digest(ini.read_bytes())
        included_hashes.add(entry_hash)
        known = catalog.get(entry_hash, {})
        character = overrides.get(identifier) or known.get("character") or record.get("character") or UNCATEGORIZED
        name = known.get("name", record["name"]) if not record.get("character") else record["name"]
        mods.append(Mod(identifier, name, relative, norm_rel in active, character, entry_hash))

    # 扫描 d3dx.ini 中所有独立手动挂载的 INI（如 m3_remielle_full.ini 或同目录遗留的另一份 INI），防止隐式双开冲突。
    for raw_inc in raw_include_paths(main):
        norm_inc = normalize_include_str(raw_inc)
        if norm_inc in seen_include_keys:
            continue
        try:
            rel_posix = member_path(raw_inc)
        except ValueError:
            continue
        target_ini = (game / rel_posix).resolve()
        if not target_ini.is_relative_to(game.resolve()) or not target_ini.is_file():
            continue
        seen_include_keys.add(norm_inc)
        ini_data = target_ini.read_bytes()
        ini_hash = digest(ini_data)
        included_hashes.add(ini_hash)
        known = catalog.get(ini_hash, {})
        identifier = LEGACY if norm_inc == LEGACY else f"{MANUAL_PREFIX}{norm_inc}"
        character = overrides.get(character_key(identifier, ini_hash)) or known.get("character") or UNCATEGORIZED
        default_label = f"手动挂载 · {windows_include_str(raw_inc)}"
        name = known.get("name", default_label)
        mods.append(Mod(identifier, name, windows_include_str(raw_inc), True, character, ini_hash))

    # 若游戏根目录存在未挂载且未导入的 port.ini，保留在列表中供查看/迁移。
    legacy = game / LEGACY
    if legacy.is_file() and LEGACY not in seen_include_keys:
        legacy_data = legacy.read_bytes()
        legacy_hash = digest(legacy_data)
        if legacy_hash not in included_hashes:
            known = catalog.get(legacy_hash, {})
            character = overrides.get(character_key(LEGACY, legacy_hash)) or known.get("character") or UNCATEGORIZED
            name = known.get("name", "手动安装 · port.ini")
            mods.append(Mod(LEGACY, name, LEGACY, False, character, legacy_hash))

    return sorted(mods, key=lambda mod: (mod.character == UNCATEGORIZED, mod.character.casefold(), mod.name.casefold(), mod.id))


def digest(data):
    return hashlib.sha256(data).hexdigest()


def package_data(archive, label):
    members = {}
    folded = set()
    for info in archive.infolist():
        path = member_path(info.filename)
        if stat.S_ISLNK(info.external_attr >> 16):
            raise ValueError("DX12 安装包不能包含符号链接。")
        if info.is_dir():
            continue
        if path.as_posix().casefold() in folded:
            raise ValueError(f"ZIP 里有重复路径：{path}")
        folded.add(path.as_posix().casefold())
        members[path] = info
    manifests = [path for path in members if path.name.casefold() == PACKAGE_MANIFEST]
    if len(manifests) > 1:
        raise ValueError("一个 ZIP 只能包含一个 DX12 安装包清单。")
    character = ""
    if manifests:
        manifest_path = manifests[0]
        manifest = json.loads(archive.read(members[manifest_path]).decode("utf-8-sig"))
        if not isinstance(manifest, dict) or manifest.get("format") != FORMAT:
            raise ValueError("安装包没有声明 Project Bunny DX12 格式。")
        identifier, title, name = (manifest.get(field) for field in ("id", "name", "entry"))
        if (not all(isinstance(value, str) for value in (identifier, title, name))
                or not ID_PATTERN.fullmatch(identifier) or not title.strip() or any(ord(char) < 32 for char in title)):
            raise ValueError("DX12 安装包清单需要有效的 id、name 和 entry。")
        character = manifest.get("character", "")
        if not isinstance(character, str) or len(character) > 60 or any(ord(char) < 32 for char in character):
            raise ValueError("DX12 安装包的 character 应为最多 60 个字符的角色名称。")
        root = manifest_path.parent
        entry = member_path(name)
        source_config = root / entry
    else:
        candidates = [path for path in members if path.suffix.casefold() == ".ini"
                      and path.name.casefold() not in ("d3dx.ini", "d3dx_user.ini")
                      and DX12_MARKER.search(archive.read(members[path]))]
        conventional = [path for path in candidates if path.name.casefold() == "port_v2.ini"]
        if not conventional:
            conventional = [path for path in candidates if path.name.casefold() == LEGACY]
        if len(conventional) == 1:
            candidates = conventional
        if len(candidates) != 1:
            raise ValueError("请选择 DX12 Mod 安装 ZIP。原版 DX11 ZIP 或只含转换脚本的包无法直接安装。")
        source_config = candidates[0]
        root, entry = source_config.parent, PurePosixPath(source_config.name)
        identifier = "mod-" + digest(archive.read(members[source_config]))[:20]
        title = label
    if source_config not in members or entry.suffix.casefold() != ".ini":
        raise ValueError(f"ZIP 找不到入口 INI：{entry}")
    allowed = {}
    for path, info in members.items():
        if path.is_relative_to(root) and path.suffix.casefold() in ASSET_TYPES:
            relative = path.relative_to(root)
            if relative.name.casefold() not in (PACKAGE_MANIFEST, INSTALL_RECORD, "d3dx.ini", "d3dx_user.ini"):
                allowed[relative] = info
    if entry not in allowed:
        raise ValueError("入口必须是 Mod 配置，不能是 Project Bunny 主配置。")
    names = {path.as_posix().casefold() for path in allowed}
    for path, info in allowed.items():
        if path.suffix.casefold() != ".ini":
            continue
        text = archive.read(info).decode("utf-8-sig")
        for command, value in FILE_REF.findall(text):
            value = value.strip().strip('"')
            if command.casefold().endswith("s") and not PurePosixPath(value).suffix:
                continue
            target = (path.parent / member_path(value)).as_posix().casefold()
            if command.casefold() == "include_recursive":
                present = any(item.startswith(target + "/") and item.endswith(".ini") for item in names)
            else:
                present = target in names
            if not present:
                raise ValueError(f"安装包缺少 {path} 引用的文件或目录：{value}")
    return identifier, title.strip(), character.strip(), entry, allowed


def replace_file(path, data):
    with tempfile.NamedTemporaryFile(dir=path.parent, prefix="dx12-manager-", delete=False) as handle:
        staged = Path(handle.name)
        handle.write(data)
    try:
        staged.replace(path)
    finally:
        staged.unlink(missing_ok=True)


def save_config(game, previous, updated, *, live=False):
    if updated == previous:
        return
    if not live:
        require_closed_game()
    main = game / "d3dx.ini"
    if main.read_bytes() != previous:
        raise ValueError("配置在操作期间发生了变化，请刷新后重试。")
    backup = game / STORE / "original"
    backup.mkdir(parents=True, exist_ok=True)
    if not (backup / main.name).exists():
        replace_file(backup / main.name, previous)
    replace_file(main, updated)


def find_conflicting_mods(game, target_mod, all_mods):
    """查找与即将启用的 Mod 冲突的已启用配置（同 Mod 目录其它 INI、同角色、或共用 PreSkin/IB 目标哈希）。"""
    target_path = game / target_mod.include
    target_hashes = extract_override_targets(target_path.read_bytes()) if target_path.is_file() else set()
    target_norm = normalize_include_str(target_mod.include)
    target_dir = PurePosixPath(target_norm).parent
    in_managed_dir = len(target_dir.parts) >= 3 and target_dir.parts[:2] == (STORE.casefold(), "mods")

    conflicts = []
    for other in all_mods:
        if not other.enabled or other.id == target_mod.id:
            continue
        other_norm = normalize_include_str(other.include)
        if other_norm == target_norm:
            continue
        same_managed_folder = in_managed_dir and PurePosixPath(other_norm).parent == target_dir
        same_character = (target_mod.character != UNCATEGORIZED and other.character == target_mod.character)
        other_path = game / other.include
        other_hashes = extract_override_targets(other_path.read_bytes()) if other_path.is_file() else set()
        shared_hashes = bool(target_hashes and (target_hashes & other_hashes))
        if same_managed_folder or same_character or shared_hashes:
            conflicts.append(other)
    return conflicts


def install(game, filename):
    if filename.suffix.casefold() != ".zip":
        raise ValueError("只能导入 DX12 Mod ZIP 安装包。")
    with ZipFile(filename) as archive:
        identifier, title, character, entry, assets = package_data(archive, filename.stem)
        store = game / STORE / "mods"
        destination = store / identifier
        if destination.exists():
            raise ValueError(f"{title} 已安装。可直接在列表中启用或禁用。")
        entry_data = archive.read(assets[entry])
        record = {"name": title, "entry": entry.as_posix(), "entry_hash": digest(entry_data)}
        if character:
            record["character"] = character
        main = (game / "d3dx.ini").read_bytes()
        legacy = game / LEGACY
        adopt = LEGACY in active_includes(main) and legacy.is_file() and legacy.read_bytes() == entry_data
        if adopt:
            require_closed_game()
        store.mkdir(parents=True, exist_ok=True)
        stage = store / (".import-" + uuid4().hex)
        stage.mkdir()
        try:
            for path, info in assets.items():
                target = stage / path
                target.parent.mkdir(parents=True, exist_ok=True)
                with archive.open(info) as reader, target.open("wb") as writer:
                    shutil.copyfileobj(reader, writer)
            (stage / INSTALL_RECORD).write_text(json.dumps(record, ensure_ascii=False), encoding="utf-8")
            stage.rename(destination)
            if adopt:
                included = windows_include_str(os.fspath((destination / entry).relative_to(game)))
                updated = change_include(change_include(main, LEGACY, False), included, True)
                try:
                    save_config(game, main, updated)
                except (OSError, ValueError, subprocess.SubprocessError):
                    destination.rename(stage)
                    raise
        finally:
            if stage.exists() and stage.resolve().parent == store.resolve():
                shutil.rmtree(stage)
    gate_hint = ""
    if V3_PRESKIN_MARKER.search(entry_data) and not NATIVE_PALETTE_GATE.search(main):
        gate_hint = " 注意：该 Mod 为 v3 单次 PreSkin 版本，请确认 d3dx.ini 已配置 [DX12Gates] descriptor_native_palette_views = 1。"
    base_msg = f"已导入并接管现有启用状态：{title}" if adopt else f"已安装：{title}。点击列表左侧启用。"
    return base_msg + gate_hint


def toggle(game, identifier):
    all_mods = list_mods(game)
    mod = next((item for item in all_mods if item.id == identifier), None)
    if mod is None:
        raise ValueError("列表里的 Mod 已变化，请刷新后重试。")
    main = (game / "d3dx.ini").read_bytes()
    enabling = not mod.enabled
    pids = game_pids()

    updated = main
    disabled_conflicts = []
    if enabling:
        for conflict in find_conflicting_mods(game, mod, all_mods):
            updated = change_include(updated, conflict.include, False)
            disabled_conflicts.append(f"{conflict.name} ({conflict.include})")
    updated = change_include(updated, mod.include, enabling)
    save_config(game, main, updated, live=True)

    state = "启用" if enabling else "禁用"
    conflict_hint = ""
    if disabled_conflicts:
        conflict_hint = f" 已自动停用冲突配置：{', '.join(disabled_conflicts)}。"
    gate_hint = ""
    if enabling and not NATIVE_PALETTE_GATE.search(main):
        entry_path = game / mod.include
        if entry_path.is_file() and V3_PRESKIN_MARKER.search(entry_path.read_bytes()):
            gate_hint = " 注意：d3dx.ini 未检测到 [DX12Gates] descriptor_native_palette_views = 1，请先开启以匹配 v3 Mod。"
    if not pids:
        return f"已{state}：{mod.name}。" + conflict_hint + gate_hint
    if len(pids) != 1:
        return f"已保存{state}设置：{mod.name}。检测到多个游戏进程，请在目标游戏中按 F10。" + conflict_hint + gate_hint
    try:
        reload_game(pids[0], game / GAME_EXE)
    except (OSError, ValueError) as error:
        return f"已保存{state}设置：{mod.name}。{error} 可在游戏内按 F10 应用。" + conflict_hint + gate_hint
    return f"已{state}并热重载：{mod.name}。" + conflict_hint + gate_hint


def worker():
    parser = argparse.ArgumentParser()
    parser.add_argument("--game", type=Path, required=True)
    parser.add_argument("--result", type=Path, required=True)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--install", type=Path)
    action.add_argument("--toggle")
    args = parser.parse_args()
    try:
        game = validate_game(args.game)
        store = game / STORE
        store.mkdir(exist_ok=True)
        with (store / "manager.lock").open("a+b") as lock:
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
            message = install(game, args.install) if args.install else toggle(game, args.toggle)
        result = {"success": True, "message": message}
    except (OSError, ValueError, KeyError, BadZipFile, subprocess.SubprocessError) as error:
        result = {"success": False, "message": str(error)}
    args.result.write_text(json.dumps(result, ensure_ascii=False), encoding="utf-8")


if __name__ == "__main__":
    worker()
