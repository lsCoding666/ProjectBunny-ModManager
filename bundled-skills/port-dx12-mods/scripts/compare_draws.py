"""按索引范围对照多份抓帧里的像素纹理槽与顶点流。"""

import argparse
from collections import defaultdict
import json
from pathlib import Path


def load_capture(path, hashes, first, count, instances):
    calls = {}
    index_matches = {}
    bindings = defaultdict(list)
    invalid = 0
    if path.is_dir():
        path = path / "log.jsonl"
    with path.open("rb") as capture:
        for line in capture:
            if not any(marker in line for marker in (b'"DrawIndexedInstanced"', b'"BindIA"', b'"BindResource"')):
                continue
            try:
                row = json.loads(line)
            except ValueError:
                invalid += 1
                continue
            call = (row.get("call_index"), row.get("pso"))
            func = row.get("func")
            if call[0] is None:
                continue
            if func == "DrawIndexedInstanced":
                params = row.get("start_index"), row.get("index_count"), row.get("instance_count")
                if params == (first, count, instances):
                    calls[call] = row
            elif func == "BindIA" and row.get("role") == "IB":
                found = {row.get(field, "").lower() for field in ("hash", "hunt_hash") if row.get(field)}
                if hashes & found:
                    index_matches[call] = row
            elif func == "BindIA" and row.get("role") == "VB":
                bindings[call].append(row)
            elif (func == "BindResource" and row.get("kind") == "SRV"
                  and row.get("space", 0) == 0 and row.get("shader_visibility") in (0, 5, None)
                  and not row.get("bind", "").startswith("compute") and row.get("dim", "").startswith("TEXTURE")):
                bindings[call].append(row)
    passes = []
    for call, row in sorted(calls.items(), key=lambda item: item[0][0]):
        if call not in index_matches:
            continue
        vertex = []
        textures = []
        for view in bindings[call]:
            if view.get("role") == "VB":
                fields = ("slot", "resource", "stride", "bytes", "producer_cs", "producer_call_index")
                vertex.append({key: view[key] for key in fields if key in view})
            else:
                fields = ("reg", "fmt", "fmt_name", "width", "height", "resource", "hash", "shader_visibility")
                textures.append({key: view[key] for key in fields if key in view})
        passes.append({"call": row["call_index"], "pso": row.get("pso"), "vs": row.get("vs"), "ps": row.get("ps"),
                       "ib_hash": index_matches[call].get("hash"), "vertex_streams": vertex,
                       "textures": sorted(textures, key=lambda view: view.get("reg", -1))})
    if not passes:
        raise ValueError(f"{path} 没有匹配的绘制（无法解析的关联记录 {invalid} 条）")
    return {"capture": str(path), "invalid_binding_rows": invalid, "passes": passes}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("capture", type=Path, nargs="+", help="抓帧目录或 JSONL 文件")
    parser.add_argument("--ib", required=True, action="append", help="八位 DX12 IB 哈希，可重复指定")
    parser.add_argument("--first", required=True, type=int)
    parser.add_argument("--count", required=True, type=int)
    parser.add_argument("--instances", type=int, default=1)
    parser.add_argument("--out", required=True, type=Path)
    args = parser.parse_args()
    try:
        result = [load_capture(path, {value.lower() for value in args.ib}, args.first, args.count, args.instances)
                  for path in args.capture]
    except (OSError, ValueError) as error:
        parser.exit(1, f"{error}\n")
    with args.out.open("x", encoding="utf-8") as output:
        json.dump(result, output, ensure_ascii=False, indent=2)
        output.write("\n")


if __name__ == "__main__":
    main()
