"""从原版 Lindverne Mod（ZIP 或已解压目录）生成 DX12 v3 单次 PreSkin 移植资源与配置。"""
import argparse
from hashlib import sha256
from pathlib import Path, PurePosixPath
import re
from struct import iter_unpack, pack
from zipfile import ZipFile


DEFAULT_SKILL_SHADERS = Path(__file__).resolve().parents[2] / "shaders"
V3_SHADER = "generic_lbs_skin_dx12.cso"
INDEX_FILES = (
    ("LOD0.c0975bbf-64986-0-Index.buf", 27506),
    ("LOD0.c0975bbf-5760-64986-Index.buf", 27506),
    ("LOD0.c0975bbf-192-70746-Index.buf", 27506),
    ("LOD0.41a44a7a-16581-0-Index.buf", 4723),
    ("LOD0.d7f5ad00-15927-0-Index.buf", 8232),
    ("LOD0.d7f5ad00-13998-15927-Index.buf", 8232),
)


def read_source_files(original: Path):
    """兼容原版 .zip 压缩包或包含 Meshes/Textures 的目录。"""
    original = Path(original)
    if original.is_dir():
        meshes_dir = original / "Meshes"
        textures_dir = original / "Textures"
        if not meshes_dir.is_dir() or not textures_dir.is_dir():
            sub = [p for p in original.iterdir() if p.is_dir() and (p / "Meshes").is_dir() and (p / "Textures").is_dir()]
            if len(sub) == 1:
                meshes_dir, textures_dir = sub[0] / "Meshes", sub[0] / "Textures"
            else:
                raise ValueError(f"目录内找不到 Meshes/Textures：{original}")
        return (
            lambda name: (meshes_dir / name).read_bytes(),
            lambda name: (textures_dir / name).read_bytes(),
        )
    if original.is_file() and original.suffix.lower() == ".zip":
        with ZipFile(original) as archive:
            meshes, textures = {}, {}
            for info in archive.infolist():
                if info.is_dir():
                    continue
                parts = PurePosixPath(info.filename.replace("\\", "/")).parts
                if len(parts) >= 2 and parts[-2].casefold() == "meshes":
                    meshes[parts[-1]] = archive.read(info)
                elif len(parts) >= 2 and parts[-2].casefold() == "textures":
                    textures[parts[-1]] = archive.read(info)
        if not meshes or not textures:
            raise ValueError(f"ZIP 内找不到 Meshes/Textures：{original}")
        return (lambda name: meshes[name], lambda name: textures[name])
    raise ValueError(f"输入须为原版 .zip 或含 Meshes/Textures 的目录：{original}")


def convert_index_r32_to_r16(data: bytes, vertex_count: int, label: str) -> bytes:
    """将 r32_uint 索引缓冲无损转换为 r16_uint，保留原有分段偏移并校验顶点上限。"""
    if len(data) % 4 != 0:
        raise ValueError(f"{label} 字节长度不是 4 的倍数：{len(data)}")
    values = [value for value, in iter_unpack("<I", data)]
    if not values or len(values) % 3 != 0:
        raise ValueError(f"{label} 索引数量异常：{len(values)}")
    max_val = max(values)
    if max_val > 65535 or max_val >= vertex_count:
        raise ValueError(f"{label} 最大顶点索引 {max_val} 越界（顶点数 {vertex_count}）")
    return pack(f"<{len(values)}H", *values)


def prepare(original: Path, output: Path, *, shader_dir: Path, verify_manifest: bool = True, write_manifest: bool = False):
    package = Path(__file__).resolve().parent
    ini_bytes = (package / "port_v2.ini").read_bytes()
    ini_text = ini_bytes.decode("utf-8")
    read_mesh, read_texture = read_source_files(original)

    index_map = {}
    for name, vertex_count in INDEX_FILES:
        index_map[name] = convert_index_r32_to_r16(read_mesh(name), vertex_count, name)

    resources = set(re.findall(r"(?m)^filename\s*=\s*([^\r\n]+)", ini_text))
    files = {"port_v2.ini": ini_bytes}
    for resource in sorted(resources):
        folder, name = resource.split("/", 1)
        if folder == "PortTextures":
            files[resource] = read_texture(name)
        elif folder == "PortMeshes":
            files[resource] = index_map[name] if name in index_map else read_mesh(name)
        else:
            raise ValueError(f"未知资源目录：{resource}")

    shader_path = shader_dir / V3_SHADER
    if not shader_path.is_file():
        raise ValueError(f"缺少通用 4-bone 蒙皮着色器：{shader_path}")
    files[f"shaders/{V3_SHADER}"] = shader_path.read_bytes()

    manifest_path = package / "资源校验.tsv"
    if verify_manifest and not write_manifest and manifest_path.is_file():
        expected = {}
        for line in manifest_path.read_text(encoding="utf-8-sig").splitlines()[1:]:
            if not line.strip():
                continue
            name, size, digest = line.split("\t")
            expected[name] = (int(size), digest)
        for name, data in files.items():
            if name in expected and expected[name] != (len(data), sha256(data).hexdigest().upper()):
                raise ValueError(f"校验不匹配：{name}")

    if write_manifest:
        lines = ["path\tbytes\tsha256"]
        for name in sorted(files):
            data = files[name]
            lines.append(f"{name}\t{len(data)}\t{sha256(data).hexdigest().upper()}")
        manifest_path.write_text("\n".join(lines) + "\n", encoding="utf-8")

    output.mkdir(parents=True, exist_ok=True)
    if any(output.iterdir()):
        raise ValueError(f"输出目录非空，请清理或换新目录：{output}")
    for name, data in files.items():
        destination = output / name
        destination.parent.mkdir(parents=True, exist_ok=True)
        destination.write_bytes(data)

    print(f"已按 v3 单次 PreSkin 标准生成 {len(files)} 个文件 -> {output}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("original", type=Path, help="原版 lindverne_og_high_heels_recolor_v02.zip 或目录")
    parser.add_argument("output", type=Path, help="空输出目录")
    parser.add_argument("--shader-dir", type=Path, default=DEFAULT_SKILL_SHADERS, help="通用蒙皮 .cso 所在目录")
    parser.add_argument("--write-manifest", action="store_true", help="生成或更新 资源校验.tsv")
    parser.add_argument("--no-verify", action="store_true", help="跳过 资源校验.tsv 校验")
    args = parser.parse_args()
    prepare(
        args.original,
        args.output,
        shader_dir=args.shader_dir,
        verify_manifest=not args.no_verify,
        write_manifest=args.write_manifest,
    )
