"""从原版赛车服 ZIP 重建蕾米埃尔 DX12 v3（默认，0.22ms 裙摆 + 单次 PreSkin）或 legacy 安装文件。"""

import argparse
import hashlib
import json
import re
import shutil
import sys
import tempfile
from pathlib import Path, PurePosixPath
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from port_audit import stage_meshes


PACKAGE = Path(__file__).resolve().parent
ASSETS = "RemielleStageMeshes"
ORIGINAL = PurePosixPath("RemielleRaceQueen")
SOURCE_HASH = "6a99169d882a03ebaef5e3a290e310c15c408b480a1cce60757fca95ebd1cf37"


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def prepare(mod, output, dll=None, *, legacy=False):
    if sha256(mod) != SOURCE_HASH:
        raise ValueError("原 ZIP 的 SHA-256 与验收版本不一致")
    if output.exists():
        raise FileExistsError(f"请指定尚未存在的输出目录：{output}")

    entry_name = "port.ini" if legacy else "port_v2.ini"
    ini = PACKAGE / entry_name
    ini_text = ini.read_text(encoding="utf-8")
    filenames = re.findall(r"^\s*filename\s*=[ \t]*([^\r\n]+)", ini_text, re.M | re.I)
    paths = {PurePosixPath(name.strip()) for name in filenames}
    if not paths or any(path.is_absolute() or path.parts[0] != ASSETS or ".." in path.parts for path in paths):
        raise ValueError("安装配置包含无法重建的资源路径")

    profile = json.loads((PACKAGE / "remielle-geometry.json").read_text(encoding="utf-8"))
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="remielle-dx12-", dir=output.parent) as temp:
        work = Path(temp)
        install = work / "install"
        stage_meshes(profile, mod, work)
        install.mkdir()
        (work / "PortMeshes").rename(install / ASSETS)
        with ZipFile(mod) as package:
            for path in sorted(paths):
                destination = install.joinpath(*path.parts)
                if destination.is_file():
                    continue
                if path.parent == PurePosixPath(ASSETS, "BodyMaterials") and path.suffix.lower() == ".dds":
                    item = ORIGINAL / path.name
                elif path == PurePosixPath(ASSETS, "Skirt", "rq_skirt_sb19_data.buf"):
                    item = ORIGINAL / "res" / path.name
                else:
                    raise ValueError(f"原 ZIP 缺少资源映射：{path}")
                destination.parent.mkdir(parents=True, exist_ok=True)
                destination.write_bytes(package.read(str(item)))

        shader_names = ["rq_skirt_dx12-test.cso"]
        if not legacy:
            shader_names.append("rq_skin_dx12.cso")
        for shader_name in shader_names:
            shader = PurePosixPath(ASSETS, "Skirt", shader_name)
            destination = install.joinpath(*shader.parts)
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(PACKAGE / "Skirt" / shader.name, destination)

        shutil.copyfile(ini, install / entry_name)
        if dll is not None:
            shutil.copyfile(dll, install / "d3d12.dll")
        files = sorted(path for path in install.rglob("*") if path.is_file())
        checksums = [f"{sha256(path)}  {path.relative_to(install).as_posix()}" for path in files]
        (install / "SHA256SUMS.txt").write_text("\n".join(checksums) + "\n", encoding="utf-8")
        install.rename(output)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("original_zip", type=Path, help="原版 remielleracequeen.zip")
    parser.add_argument("output", type=Path, help="不存在的输出目录")
    parser.add_argument("--dll", type=Path, help="可选，单独提供已经确认兼容的 DLL")
    parser.add_argument("--legacy", action="store_true", help="生成旧版 port.ini（默认生成 v3 port_v2.ini + 0.22ms 裙摆与单次蒙皮 .cso）")
    args = parser.parse_args()
    try:
        prepare(args.original_zip.resolve(), args.output.resolve(), args.dll, legacy=args.legacy)
    except (OSError, ValueError, KeyError) as error:
        parser.exit(1, f"重建失败：{error}\n")
    print(f"已生成安装文件和 SHA-256 校验清单：{args.output.resolve()}")


if __name__ == "__main__":
    main()
