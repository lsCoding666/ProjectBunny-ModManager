"""将已转换好的配置和资源打成管理器可导入的 DX12 ZIP（支持自动附带 PendingMods 预览图与来源信息）。"""

import argparse
import json
from pathlib import Path
import sys
import tempfile
from zipfile import ZIP_DEFLATED, ZipFile


sys.path.insert(0, str(Path(__file__).resolve().parent / "mod_manager"))
from manager import ASSET_TYPES, FORMAT, PACKAGE_MANIFEST, package_data

PREVIEW_NAMES = {"preview.jpg", "preview.png", "preview.jpeg", "cover.jpg", "cover.png", "thumb.jpg", "thumb.png"}


def pack(source, output, manifest, preview=None, overwrite=False):
    if not source.is_dir() or not (source / manifest["entry"]).is_file():
        raise ValueError("请提供含入口 INI 和资源的已转换目录。")
    if output.suffix.lower() != ".zip":
        raise ValueError("输出须为 .zip 文件。")
    if output.exists() and not overwrite:
        raise ValueError("输出 ZIP 已存在（如需覆盖请传 --overwrite）。")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="dx12-package-", dir=output.parent) as stage:
        draft = Path(stage) / "package.zip"
        has_preview = False
        with ZipFile(draft, "w", ZIP_DEFLATED) as archive:
            archive.writestr(PACKAGE_MANIFEST, json.dumps(manifest, ensure_ascii=False, indent=2))
            for path in sorted(source.rglob("*")):
                relative = path.relative_to(source)
                if path.is_symlink():
                    raise ValueError(f"请把链接目标复制到源目录：{relative}")
                if (path.is_file() and path.suffix.lower() in ASSET_TYPES
                        and path.name.casefold() not in (PACKAGE_MANIFEST, ".package.json", "d3dx.ini", "d3dx_user.ini")):
                    if len(relative.parts) == 1 and path.name.casefold() in PREVIEW_NAMES:
                        has_preview = True
                    archive.write(path, relative.as_posix())
            if preview and preview.is_file() and not has_preview:
                ext = preview.suffix.lower()
                if ext not in (".jpg", ".jpeg", ".png"):
                    ext = ".jpg"
                archive.write(preview, f"preview{ext}")
        with ZipFile(draft) as archive:
            bad = archive.testzip()
            if bad:
                raise ValueError(f"ZIP 校验失败：{bad}")
            package_data(archive, output.stem)
        if output.exists() and overwrite:
            output.unlink()
        draft.rename(output)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--id", required=True, help="小写字母、数字、连字符组成的稳定 Mod ID")
    parser.add_argument("--name", required=True)
    parser.add_argument("--character", default="")
    parser.add_argument("--entry", default="port_v2.ini")
    parser.add_argument("--source-url", default="", help="来源页面 URL（如 GameBanana 链接）")
    parser.add_argument("--notes", default="", help="备注信息（作者、版本等）")
    parser.add_argument("--preview", type=Path, help="预览图路径（打入包根目录 preview.jpg/png）")
    parser.add_argument("--source-meta", type=Path, help="PendingMods 下的 source-meta.json，自动补齐来源/备注/预览图")
    parser.add_argument("--overwrite", action="store_true", help="允许覆盖已存在的输出 ZIP")
    args = parser.parse_args()

    source_url = args.source_url.strip()
    notes = args.notes.strip()
    preview = args.preview.resolve() if args.preview else None

    if args.source_meta:
        meta_path = args.source_meta.resolve()
        if not meta_path.is_file():
            parser.exit(1, f"找不到 source-meta.json：{meta_path}\n")
        meta = json.loads(meta_path.read_text(encoding="utf-8-sig"))
        if not source_url and meta.get("ProfileUrl"):
            source_url = str(meta["ProfileUrl"]).strip()
        if not notes:
            parts = []
            if meta.get("Submitter"):
                parts.append(f"原作者：{meta['Submitter']}")
            if meta.get("Version"):
                parts.append(f"版本：{meta['Version']}")
            notes = " · ".join(parts)
        if preview is None and meta.get("PreviewImage"):
            candidate = meta_path.parent / str(meta["PreviewImage"])
            if candidate.is_file():
                preview = candidate

    manifest = {"format": FORMAT, "id": args.id, "name": args.name, "character": args.character, "entry": args.entry}
    if source_url:
        manifest["sourceUrl"] = source_url
    if notes:
        manifest["notes"] = notes

    try:
        pack(args.source.resolve(), args.output.resolve(), manifest, preview=preview, overwrite=args.overwrite)
    except (OSError, ValueError) as error:
        parser.exit(1, f"{error}\n")
    print(args.output.resolve())


if __name__ == "__main__":
    main()
