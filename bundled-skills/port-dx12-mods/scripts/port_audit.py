"""读取 DX11 Mod（ZIP 或目录）与 DX12 抓帧，生成证据报告或 v3/legacy 几何配置。"""
import argparse
from collections import defaultdict
import json
from pathlib import Path, PurePosixPath
import re
import shutil
from struct import iter_unpack, pack
from zipfile import ZipFile


ASSIGNMENT = re.compile(r"(?m)^\s*([\w.\\-]+)\s*=\s*([^\r\n;]+)")
DRAW = re.compile(r"(?mi)^\s*drawindexed\s*=\s*(\d+),\s*(\d+),\s*(-?\d+)")
SECTION_RE = re.compile(r"(?ms)^\[([^\]\r\n]+)\]\s*\r?\n(.*?)(?=^\[|\Z)")
GLOBAL_VAR_RE = re.compile(r"(?mi)^\s*global(?:\s+persist)?\s+(\$\w+)")
TEXTURE_HINT_RE = re.compile(r"(?mi)^\s*(?:ps-t\d+|Resource\\[^\r\n=]+|run\s*=\s*CommandList\\[^\r\n]*SetTextures)")
FORMATS = {"r16_uint": ("H", 2), "r32_uint": ("I", 4)}
SKILL_SHADERS = Path(__file__).resolve().parents[1] / "shaders"


def assignments(body):
    return {key.lower(): value.strip() for key, value in ASSIGNMENT.findall(body)}


def read_mod_entries(source):
    """统一读取原 Mod 的 ZIP 压缩包或已解压目录，返回 (namelist, reader_fn)。"""
    source = Path(source)
    if source.is_dir():
        mapping = {}
        for path in sorted(source.rglob("*")):
            if path.is_file():
                rel = path.relative_to(source).as_posix()
                mapping[rel] = path
        return list(mapping.keys()), lambda name: mapping[name].read_bytes()
    if source.is_file() and source.suffix.lower() == ".zip":
        with ZipFile(source) as package:
            data = {name: package.read(name) for name in package.namelist() if not name.endswith("/")}
        return list(data.keys()), lambda name: data[name]
    raise ValueError(f"原 Mod 须为 .zip 压缩包或已解压目录：{source}")


def draws_have_overlap(draws):
    """判断同一 IB 上的多个 drawindexed 区间是否存在重叠（常见于 if 换装/换鞋跟互斥或复用分支）。"""
    spans = sorted((start, start + count) for count, start, _ in draws if count > 0)
    return any(spans[i][1] > spans[i + 1][0] for i in range(len(spans) - 1))


def draws_have_gaps_or_reorder(draws):
    """判断同一 IB 上的 drawindexed 区间是否存在空隙或乱序（pack 会改变后续分段偏移，应优先使用 convert 原位转换）。"""
    cursor = 0
    for count, start, _ in draws:
        if count <= 0:
            continue
        if start != cursor:
            return True
        cursor += count
    return False


def single_ini_inventory(ini, namelist, read_bytes):
    base = ini.rpartition("/")[0]
    text = read_bytes(ini).decode("utf-8-sig", errors="replace")

    raw_sections = SECTION_RE.findall(text)
    seen = {}
    duplicate_sections = []
    sections = []
    for name, body in raw_sections:
        key = name.casefold()
        if key in seen:
            duplicate_sections.append(name)
        seen[key] = True
        sections.append((name, body))

    resources = {}
    globals_declared = []
    for name, body in sections:
        lower = name.lower()
        if lower.startswith("resource"):
            resources[name.casefold()] = assignments(body)
        elif lower.startswith("constants"):
            globals_declared.extend(v.lower() for v in GLOBAL_VAR_RE.findall(body))

    files = {name.casefold(): name for name in namelist}
    meshes = []
    texture_overrides = []
    keys = {}
    compute = {}
    vertex_limits = {}
    blend_resources = []
    vertex_resources = []

    for name, body in sections:
        fields = assignments(body)
        lower = name.lower()
        if lower.startswith("key"):
            keys[name] = fields
        if lower.startswith("customshader") and "cs" in fields:
            compute[name] = fields
        if "vertexlimitraise" in lower:
            vertex_limits[name] = fields
        if lower.startswith("resource") and "filename" in fields and "stride" in fields:
            stride_val = int(fields["stride"]) if fields["stride"].isdigit() else None
            rel_file = fields["filename"].replace("\\", "/").removeprefix("./")
            entry = files.get(f"{base}/{rel_file}".lstrip("/").casefold()) or files.get(rel_file.casefold())
            byte_size = len(read_bytes(entry)) if entry else None
            vcount = (byte_size // stride_val) if (byte_size and stride_val and byte_size % stride_val == 0) else None
            role = None
            if "position" in lower or "position" in rel_file.lower():
                role = "Position"
            elif "blend" in lower or "blend" in rel_file.lower():
                role = "Blend"
            elif "texcoord" in lower or "texcoord" in rel_file.lower():
                role = "Texcoord"
            if role:
                vertex_resources.append(dict(
                    ini=ini,
                    section=name,
                    role=role,
                    filename=rel_file,
                    stride=stride_val,
                    bytes=byte_size,
                    vertex_count=vcount,
                ))
        if lower.startswith("resource") and "blend" in lower and "filename" in fields:
            stride = fields.get("stride", "")
            blend_resources.append(dict(
                ini=ini,
                section=name,
                filename=fields["filename"],
                stride=int(stride) if stride.isdigit() else None,
                skin_type=("1-bone" if stride == "4" else "4-bone" if stride == "32" else "unknown"),
            ))
        if not lower.startswith("textureoverride"):
            continue
        named_range = re.fullmatch(r"TextureOverride_LOD\d+\.[0-9a-f]{8}_(\d+)_(\d+)", name, re.I)
        default_count, default_first = named_range.groups() if named_range else ("", "0")
        count = fields.get("match_index_count", default_count)
        first = fields.get("match_first_index", default_first)
        if not count.isdigit() or not first.isdigit() or "hash" not in fields:
            if "hash" in fields and "ib" not in fields and TEXTURE_HINT_RE.search(body):
                texture_overrides.append(dict(
                    ini=ini,
                    section=name,
                    dx11_hash=fields["hash"],
                    note="纯材质/贴图覆盖段（无几何替换，如面部妆容）；NativePaletteViews=1 下注意按 ps filter_index 区分主色槽与阴影/轮廓槽",
                ))
            continue
        draws = [(int(c), int(s), int(b)) for c, s, b in DRAW.findall(body)]
        has_overlap = draws_have_overlap(draws)
        has_gaps = draws_have_gaps_or_reorder(draws)
        all_zero_base = all(b == 0 for _, _, b in draws)
        mesh = dict(ini=ini, section=name, dx11_hash=fields["hash"], count=int(count),
                    first=int(first), draws=draws, has_branch_overlap=has_overlap,
                    has_index_gaps=has_gaps)
        resource = resources.get(fields.get("ib", "").casefold(), {})
        if "filename" in resource:
            filename = resource["filename"].replace("\\", "/").removeprefix("./")
            entry = files.get(f"{base}/{filename}".lstrip("/").casefold())
            fmt = resource.get("format", "").lower().removeprefix("dxgi_format_")
            mesh.update(index_file=filename, index_format=fmt)
            if entry and fmt in FORMATS:
                code, size = FORMATS[fmt]
                indices = [v for v, in iter_unpack("<" + code, read_bytes(entry))]
                if not indices or any(start + cnt > len(indices) for cnt, start, _ in draws):
                    raise ValueError(f"{name} 的索引分段超出资源范围")
                max_idx = max(indices)
                rec_fmt = "r32_uint" if max_idx > 65535 else "r16_uint"
                rec_mode = "convert" if (all_zero_base and (has_overlap or has_gaps)) else "pack"
                mesh.update(index_entries=len(indices), index_bytes=len(indices) * size,
                            max_index=max_idx, recommended_dx12_index_format=rec_fmt,
                            recommended_index_mode=rec_mode)
                if draws:
                    max_draw_v = max(
                        max(indices[start:start + cnt]) + base_vertex
                        for cnt, start, base_vertex in draws if cnt
                    )
                    mesh["max_draw_vertex"] = max_draw_v
                    if max_draw_v > 65535:
                        mesh["recommended_dx12_index_format"] = "r32_uint"
        meshes.append(mesh)

    return dict(
        ini=ini,
        meshes=meshes,
        texture_overrides=texture_overrides,
        blend_resources=blend_resources,
        vertex_resources=vertex_resources,
        keys=keys,
        custom_compute=compute,
        vertex_limits=vertex_limits,
        duplicate_sections=duplicate_sections,
        globals_declared=globals_declared,
    )


def mod_inventory(source, ini_name=None):
    namelist, read_bytes = read_mod_entries(source)
    inis = [name for name in namelist if name.lower().endswith(".ini")
            and not Path(name).name.lower().startswith("disabled")]
    if not inis:
        raise ValueError(f"未在 {source} 中找到可用的 .ini 文件")
    if ini_name:
        selected = [name for name in inis if Path(name).name == ini_name or name == ini_name]
        if len(selected) != 1:
            raise ValueError(f"--ini 未唯一匹配：{ini_name}。候选：{inis}")
    else:
        selected = inis

    per_ini = [single_ini_inventory(ini, namelist, read_bytes) for ini in selected]
    texture_count = sum(Path(name).suffix.lower() == ".dds" for name in namelist)

    if len(per_ini) == 1:
        single = per_ini[0]
        dup_globals = sorted({g for g in single["globals_declared"] if single["globals_declared"].count(g) > 1})
        return dict(
            ini=single["ini"],
            inis=[single["ini"]],
            meshes=single["meshes"],
            texture_overrides=single["texture_overrides"],
            blend_resources=single["blend_resources"],
            vertex_resources=single["vertex_resources"],
            keys=single["keys"],
            custom_compute=single["custom_compute"],
            vertex_limits=single["vertex_limits"],
            duplicate_sections=single["duplicate_sections"],
            duplicate_globals=dup_globals,
            texture_count=texture_count,
        )

    meshes = []
    texture_overrides = []
    blend_resources = []
    vertex_resources = []
    keys = {}
    compute = {}
    vertex_limits = {}
    duplicate_sections = []
    global_sources = defaultdict(list)

    for item in per_ini:
        tag = Path(item["ini"]).name
        meshes.extend(item["meshes"])
        texture_overrides.extend(item["texture_overrides"])
        blend_resources.extend(item["blend_resources"])
        vertex_resources.extend(item["vertex_resources"])
        for k, v in item["keys"].items():
            keys[f"{tag}::{k}" if k in keys else k] = v
        for k, v in item["custom_compute"].items():
            compute[f"{tag}::{k}" if k in compute else k] = v
        for k, v in item["vertex_limits"].items():
            vertex_limits[f"{tag}::{k}" if k in vertex_limits else k] = v
        duplicate_sections.extend(f"{tag}::{s}" for s in item["duplicate_sections"])
        for g in item["globals_declared"]:
            global_sources[g].append(tag)

    dup_globals = sorted(g for g, srcs in global_sources.items() if len(srcs) > 1)
    return dict(
        ini=selected[0],
        inis=selected,
        meshes=meshes,
        texture_overrides=texture_overrides,
        blend_resources=blend_resources,
        vertex_resources=vertex_resources,
        keys=keys,
        custom_compute=compute,
        vertex_limits=vertex_limits,
        duplicate_sections=duplicate_sections,
        duplicate_globals=dup_globals,
        texture_count=texture_count,
    )


def capture_rows(paths):
    for path in paths:
        with path.open("rb") as capture:
            for line in capture:
                if not any(marker in line for marker in
                           (b'"BindIA"', b'"BindResource"', b'"DrawIndexedInstanced"', b'"Dispatch"')):
                    continue
                try:
                    row = json.loads(line)
                except ValueError as error:
                    raise ValueError(f"抓帧绑定记录无法解析：{path}") from error
                yield path.parent.name, row


def captures(roots):
    paths = set()
    for root in roots:
        if not root.exists():
            raise ValueError(f"抓帧路径不存在：{root}")
        paths.update(root.rglob("log.jsonl") if root.is_dir() else [root])
    return sorted(paths)


def draw_key(capture, row):
    return capture, row.get("call_index"), row.get("pso")


def inspect_captures(paths):
    indexed = []
    draws = {}
    vertices = defaultdict(list)
    inputs = defaultdict(list)
    dispatches = {}
    pixel = defaultdict(list)
    for capture, row in capture_rows(paths):
        key = draw_key(capture, row)
        if row["func"] == "BindIA" and row.get("role") == "IB":
            indexed.append((key, row))
        elif row["func"] == "BindIA" and row.get("role") == "VB":
            vertices[key].append(row)
        elif row["func"] == "DrawIndexedInstanced":
            draws[key] = row
        elif row["func"] == "Dispatch":
            dispatches[capture, row.get("call_index"), row.get("cs")] = row
        elif row["func"] == "BindResource":
            if row.get("bind") == "compute_cbv_srv_uav" and row.get("dispatch_id"):
                inputs[capture, row.get("call_index"), row.get("cs")].append(row)
            elif row.get("kind") == "SRV" and row.get("draw_id") and row.get("dim") == "TEXTURE2D":
                pixel[key].append(row)
    return indexed, draws, vertices, inputs, dispatches, pixel


def find_producer(capture, vertex, inputs, dispatches):
    parent = (capture, vertex.get("producer_call_index"), vertex.get("producer_cs"))
    bindings = inputs.get(parent, [])
    output = next((r for r in bindings if r.get("kind") == "UAV"
                   and r.get("resource") == vertex.get("resource")
                   and r.get("reg") == vertex.get("producer_reg")), None)
    if not output:
        return None
    dispatch = dispatches.get(parent, {})
    srvs = {str(r["reg"]): r.get("hash") for r in bindings if r.get("kind") == "SRV"}
    return dict(call=parent[1], cs=parent[2], srv_hashes=srvs,
                groups=[dispatch.get(f"groups_{axis}") for axis in "xyz"],
                uav=dict(slot=output["reg"], hash=output.get("hash"), bytes=output.get("bytes"),
                         stride=output.get("structure_byte_stride"), elements=output.get("num_elements")))


def candidates(mesh, indexed, draws, vertices, inputs, dispatches, pixel):
    found = defaultdict(list)
    for key, row in indexed:
        if (row.get("start_index"), row.get("index_count")) != (mesh["first"], mesh["count"]):
            continue
        draw = draws.get(key, {})
        identity = row.get("hunt_hash") or row.get("hash")
        if not identity or identity == "-":
            continue
        slots = vertices.get(key, [])
        producer = next((find_producer(key[0], vb, inputs, dispatches)
                         for vb in slots if vb.get("slot") == 0), None)
        found[identity].append(dict(capture=key[0], call=key[1], pso=key[2], ps=row.get("ps"),
                                    format=row.get("fmt"), view_bytes=row.get("view_bytes"),
                                    instances=draw.get("instance_count"),
                                    vertex_slots=[{field: vb.get(field) for field in
                                                   ("slot", "hash", "bytes", "stride")} for vb in slots],
                                    preskin=producer,
                                    srvs=sorted({(r["reg"], r.get("fmt"), r.get("hash", "-"))
                                                 for r in pixel.get(key, [])})))
    return dict(sorted(found.items()))


def select_skin_shader(blend_stride, shader_dir):
    if blend_stride == 4:
        filename = "generic_1bone_skin_dx12.cso"
    elif blend_stride == 32:
        filename = "generic_lbs_skin_dx12.cso"
    else:
        raise ValueError(f"不支持的 Blend 步长 {blend_stride}（仅内置 4B 1-bone 与 32B 4-bone 通用蒙皮着色器）")
    prefix = shader_dir.strip("/\\")
    return filename, f"{prefix}/{filename}" if prefix else filename


def inspect_skin_probes(probe_paths):
    """将 DX12 运行时蒙皮探针 JSON（skin_probe.json）转为与 inspect_captures 兼容的证据结构。"""
    indexed = []
    draws = {}
    vertices = defaultdict(list)
    inputs = defaultdict(list)
    dispatches = {}
    pixel = defaultdict(list)
    preskin_meta = {}
    shader_layouts = {}
    raw_draws = []

    for path in probe_paths:
        if not path.exists():
            raise ValueError(f"运行时探针文件不存在：{path}")
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        capture_tag = f"skin-probe:{path.stem}"
        for sh_hash, layout in (data.get("shader_layouts") or {}).items():
            shader_layouts[sh_hash] = layout

        preskin_by_id = {}
        for ps in (data.get("preskins") or []):
            pid = ps.get("id")
            if pid is None:
                continue
            preskin_by_id[pid] = ps
            cs_hash = ps.get("cs") or ""
            parent = (capture_tag, pid, cs_hash)
            groups = ps.get("groups") or [0, 0, 0]
            dispatches[parent] = {
                "groups_x": groups[0] if len(groups) > 0 else 0,
                "groups_y": groups[1] if len(groups) > 1 else 0,
                "groups_z": groups[2] if len(groups) > 2 else 0,
            }
            uav = ps.get("uav") or {}
            bindings = []
            if uav:
                bindings.append({
                    "kind": "UAV",
                    "reg": uav.get("slot", 0),
                    "resource": uav.get("gpu_va"),
                    "hash": uav.get("hash"),
                    "bytes": uav.get("bytes"),
                    "structure_byte_stride": uav.get("stride"),
                    "num_elements": uav.get("elements"),
                })
            for srv in (ps.get("srvs") or []):
                bindings.append({
                    "kind": "SRV",
                    "reg": srv.get("slot", 0),
                    "resource": srv.get("gpu_va"),
                    "hash": srv.get("hash"),
                    "bytes": srv.get("bytes"),
                    "structure_byte_stride": srv.get("stride"),
                    "num_elements": srv.get("elements"),
                    "dynamic": srv.get("dynamic", False),
                })
            inputs[parent] = bindings
            preskin_meta[parent] = ps

        for idx, draw in enumerate(data.get("draws") or []):
            ib = draw.get("ib") or {}
            ib_hash = ib.get("hash") or ""
            if not ib_hash:
                continue
            key = (capture_tag, idx, draw.get("pso"))
            ps_hash = draw.get("ps") or ""
            indexed.append((key, {
                "start_index": draw.get("first", 0),
                "index_count": draw.get("count", 0),
                "hunt_hash": ib_hash,
                "hash": ib_hash,
                "ps": ps_hash,
                "fmt": ib.get("fmt"),
                "view_bytes": ib.get("view_bytes"),
            }))
            draws[key] = {
                "instance_count": draw.get("instances", 1),
                "base_vertex": draw.get("base_vertex", 0),
            }
            pid = draw.get("preskin_id")
            linked_ps = preskin_by_id.get(pid) if pid is not None else None
            for vb in (draw.get("vbs") or []):
                vb_row = {
                    "slot": vb.get("slot", 0),
                    "hash": vb.get("hash"),
                    "bytes": vb.get("bytes"),
                    "stride": vb.get("stride"),
                    "resource": vb.get("gpu_va"),
                }
                if vb_row["slot"] == 0 and linked_ps is not None:
                    uav = linked_ps.get("uav") or {}
                    vb_row["producer_call_index"] = pid
                    vb_row["producer_cs"] = linked_ps.get("cs")
                    vb_row["producer_reg"] = uav.get("slot", 0)
                    vb_row["resource"] = uav.get("gpu_va")
                vertices[key].append(vb_row)

            layout = shader_layouts.get(ps_hash)
            if layout:
                for b in (layout.get("bindings") or []):
                    if b.get("class") == "SRV" and str(b.get("kind", "")).startswith("Texture2D"):
                        pixel[key].append({
                            "reg": b.get("reg"),
                            "fmt": b.get("kind"),
                            "hash": "static-dxil",
                        })
            raw_draws.append((capture_tag, draw, linked_ps))

    return (indexed, draws, vertices, inputs, dispatches, pixel), preskin_meta, shader_layouts, raw_draws


def merge_evidence(a, b):
    indexed = list(a[0]) + list(b[0])
    draws = dict(a[1])
    draws.update(b[1])
    vertices = defaultdict(list)
    for src in (a[2], b[2]):
        for k, v in src.items():
            vertices[k].extend(v)
    inputs = defaultdict(list)
    for src in (a[3], b[3]):
        for k, v in src.items():
            inputs[k].extend(v)
    dispatches = dict(a[4])
    dispatches.update(b[4])
    pixel = defaultdict(list)
    for src in (a[5], b[5]):
        for k, v in src.items():
            pixel[k].extend(v)
    return indexed, draws, vertices, inputs, dispatches, pixel


def _infer_mesh_stream_group(mesh, inventory):
    """按段名前缀与顶点数上界，为 DX11 网格匹配对应的 Position / Blend / Texcoord 源流。"""
    v_res = [r for r in inventory.get("vertex_resources", []) if r.get("ini") == mesh.get("ini")]
    if not v_res:
        v_res = list(inventory.get("vertex_resources", []))
    by_role = defaultdict(list)
    for r in v_res:
        by_role[r["role"]].append(r)

    max_v = mesh.get("max_draw_vertex", mesh.get("max_index", -1))
    sec_norm = re.sub(r"^textureoverride_?", "", mesh.get("section", ""), flags=re.I)
    sec_stem = re.sub(r"[A-Za-z0-9]$", "", sec_norm) if len(sec_norm) > 2 else sec_norm
    tokens = [t.lower() for t in re.split(r"[^a-zA-Z0-9]+", sec_norm) if len(t) >= 3]
    if sec_stem and len(sec_stem) >= 3 and sec_stem.lower() not in tokens:
        tokens.append(sec_stem.lower())

    chosen = {}
    for role in ("Position", "Blend", "Texcoord"):
        pool = by_role.get(role, [])
        if not pool:
            continue
        if len(pool) == 1:
            chosen[role] = pool[0]
            continue
        scored = []
        for item in pool:
            score = 0
            label = (item.get("section", "") + " " + item.get("filename", "")).lower()
            if any(tok in label for tok in tokens):
                score += 6
            vc = item.get("vertex_count")
            if vc is not None and max_v >= 0:
                if vc > max_v:
                    score += 4
                else:
                    score -= 10
            scored.append((score, -(vc or 0), item))
        scored.sort(key=lambda x: (x[0], x[1]), reverse=True)
        chosen[role] = scored[0][2]

    # 若 Position 已选定且顶点数明确，尽量让 Blend / Texcoord 与其顶点数一致
    pos = chosen.get("Position")
    if pos and pos.get("vertex_count"):
        target_vc = pos["vertex_count"]
        for role in ("Blend", "Texcoord"):
            cur = chosen.get(role)
            if cur and cur.get("vertex_count") == target_vc:
                continue
            same_vc = [r for r in by_role.get(role, []) if r.get("vertex_count") == target_vc]
            if len(same_vc) == 1:
                chosen[role] = same_vc[0]
    return chosen


def auto_map_mod(mod_path, probe_paths, *, ini_name=None, shader_model="ps_6_0"):
    """根据 DX11 原 Mod 与运行时 skin_probe.json 自动生成 v3 映射 profile JSON。"""
    inventory = mod_inventory(mod_path, ini_name)
    _, _, shader_layouts, raw_draws = inspect_skin_probes(probe_paths)

    # 按 (first, count) 索引带 PreSkin 关联的绘制（合并多 Pass，保留主渲染 Pass 信息）
    draws_by_range = defaultdict(list)
    draws_by_ib = defaultdict(list)
    for capture_tag, draw, ps in raw_draws:
        ib_hash = (draw.get("ib") or {}).get("hash") or ""
        if ib_hash:
            draws_by_ib[ib_hash].append((draw, ps))
        if ps is not None:
            draws_by_range[(draw.get("first", 0), draw.get("count", 0))].append((capture_tag, draw, ps))

    profile_meshes = []
    report_items = []
    matched_ibs = set()
    palette_producers = {}

    for mesh in inventory.get("meshes", []):
        sec = mesh["section"]
        clean_name = re.sub(r"^TextureOverride_?", "", sec, flags=re.I)
        clean_name = re.sub(r"[^A-Za-z0-9_]", "_", clean_name).strip("_") or "Mesh"
        streams = _infer_mesh_stream_group(mesh, inventory)
        pos_res = streams.get("Position")
        blend_res = streams.get("Blend")
        tc_res = streams.get("Texcoord")
        dx11_vcount = pos_res.get("vertex_count") if pos_res else None
        dx11_blend_stride = blend_res.get("stride") if blend_res else None

        raw_cands = draws_by_range.get((mesh["first"], mesh["count"]), [])
        # 按 (ib_hash, preskin_id) 去重多 Pass（主色 / 轮廓 / 阴影）
        grouped = {}
        for _, draw, ps in raw_cands:
            ib_hash = (draw.get("ib") or {}).get("hash") or ""
            pid = ps.get("id")
            gk = (ib_hash, pid)
            if gk not in grouped:
                grouped[gk] = {"ib": ib_hash, "draw": draw, "ps": ps, "ps_hashes": set(), "instances": set()}
            if draw.get("ps"):
                grouped[gk]["ps_hashes"].add(draw["ps"])
            grouped[gk]["instances"].add(draw.get("instances", 1))
            # 优先保留含 Texture2D SRV 的主渲染 Pass 作为代表
            cur_layout = shader_layouts.get(draw.get("ps") or "", {})
            prev_layout = shader_layouts.get(grouped[gk]["draw"].get("ps") or "", {})
            if len(cur_layout.get("srv_texture2d_slots") or []) > len(prev_layout.get("srv_texture2d_slots") or []):
                grouped[gk]["draw"] = draw

        scored_groups = []
        for entry in grouped.values():
            ps = entry["ps"]
            uav = ps.get("uav") or {}
            inferred = ps.get("inferred") or {}
            score = 0
            reasons = []
            if dx11_vcount is not None and uav.get("elements") == dx11_vcount:
                score += 10
                reasons.append(f"vertex_count=={dx11_vcount}")
            if dx11_blend_stride is not None and inferred.get("blend_stride") == dx11_blend_stride:
                score += 6
                reasons.append(f"blend_stride=={dx11_blend_stride}")
            if 1 in entry["instances"]:
                score += 2
                reasons.append("instances==1")
            if inferred.get("position_slot") is not None and inferred.get("blend_slot") is not None:
                score += 2
            scored_groups.append((score, reasons, entry))

        scored_groups.sort(key=lambda x: x[0], reverse=True)
        if not scored_groups:
            report_items.append({
                "dx11_section": sec,
                "first": mesh["first"],
                "count": mesh["count"],
                "confidence": "unmatched",
                "reason": "skin_probe 中未发现相同 (first, count) 且带 PreSkin 血缘的绘制",
            })
            continue

        top_score, top_reasons, best = scored_groups[0]
        tied_top = [g for g in scored_groups if g[0] == top_score]
        if len(scored_groups) == 1:
            confidence = "exact"
        elif len(tied_top) == 1:
            confidence = "disambiguated"
        else:
            confidence = "ambiguous"

        ps = best["ps"]
        inferred = ps.get("inferred") or {}
        srvs_by_slot = {int(s["slot"]): s for s in (ps.get("srvs") or [])}
        pos_slot = inferred.get("position_slot")
        blend_slot = inferred.get("blend_slot")
        pos_hash = srvs_by_slot.get(pos_slot if pos_slot is not None else 0, {}).get("hash", "")
        blend_hash = srvs_by_slot.get(blend_slot if blend_slot is not None else 1, {}).get("hash", "")
        pal_slot = inferred.get("palette_slot")
        if pal_slot is None:
            pal_slot = 2

        matched_ibs.add(best["ib"])
        if ps.get("palette_producer"):
            palette_producers[clean_name] = ps["palette_producer"]

        stream_group_tag = clean_name
        if pos_res and pos_res.get("filename"):
            stream_group_tag = re.sub(r"Position\.buf$", "", Path(pos_res["filename"]).name, flags=re.I) or clean_name
            stream_group_tag = re.sub(r"[^A-Za-z0-9_]", "_", stream_group_tag).strip("_") or clean_name

        idx_fmt = mesh.get("recommended_dx12_index_format") or "r16_uint"
        mesh_entry = {
            "name": clean_name,
            "dx11_section": sec,
            "ib": best["ib"],
            "first": mesh["first"],
            "count": mesh["count"],
            "instances": 1 if 1 in best["instances"] else sorted(best["instances"])[0],
            "palette_slot": pal_slot,
            "preskin": [ps.get("cs", ""), pos_hash, blend_hash],
            "streams": {
                "Position": [f"meshes/{stream_group_tag}_Position.buf", (pos_res or {}).get("stride") or 40],
                "Blend": [f"meshes/{stream_group_tag}_Blend.buf", (blend_res or {}).get("stride") or inferred.get("blend_stride") or 32],
                "Texcoord": [f"meshes/{stream_group_tag}_Texcoord.buf", (tc_res or {}).get("stride") or 20],
                "Index": [f"meshes/{clean_name}_Index.ib", idx_fmt],
            },
            "source_streams": {
                "Position": (pos_res or {}).get("filename", ""),
                "Blend": (blend_res or {}).get("filename", ""),
                "Texcoord": (tc_res or {}).get("filename", ""),
            },
        }
        profile_meshes.append(mesh_entry)
        report_items.append({
            "name": clean_name,
            "dx11_section": sec,
            "ib": best["ib"],
            "preskin_id": ps.get("id"),
            "cs": ps.get("cs"),
            "t0_hash": pos_hash,
            "t1_hash": blend_hash,
            "palette_slot": pal_slot,
            "blend_stride": inferred.get("blend_stride"),
            "recommended_shader": inferred.get("recommended_shader"),
            "confidence": confidence,
            "reasons": top_reasons,
            "candidate_count": len(scored_groups),
        })

    # Phase 2 静态 DXIL SRV 布局提示：为每个已匹配 IB 汇总其各 PS 的 Texture2D 槽位分布
    ps_hints = {}
    for ib_hash in sorted(matched_ibs):
        passes = []
        seen_ps = set()
        for draw, _ in draws_by_ib.get(ib_hash, []):
            psh = draw.get("ps") or ""
            if not psh or psh in seen_ps:
                continue
            seen_ps.add(psh)
            layout = shader_layouts.get(psh) or {}
            passes.append({
                "ps": psh,
                "ps_model": draw.get("ps_model", ""),
                "source": layout.get("source", ""),
                "srv_texture2d_slots": layout.get("srv_texture2d_slots", []),
                "srv_texture_slots": layout.get("srv_texture_slots", []),
                "srv_buffer_slots": layout.get("srv_buffer_slots", []),
            })
        if passes:
            passes.sort(key=lambda p: len(p["srv_texture2d_slots"]), reverse=True)
            ps_hints[ib_hash] = passes

    return {
        "ini": ini_name if ini_name else (inventory["ini"] if len(inventory.get("inis", [])) == 1 else None),
        "shader_model": shader_model,
        "meshes": profile_meshes,
        "_auto_map_report": {
            "matched": sum(1 for r in report_items if r["confidence"] in ("exact", "disambiguated")),
            "ambiguous": sum(1 for r in report_items if r["confidence"] == "ambiguous"),
            "unmatched": sum(1 for r in report_items if r["confidence"] == "unmatched"),
            "items": report_items,
            "palette_producers": palette_producers,
            "ps_srv_hints_by_ib": ps_hints,
            "texture_overrides": inventory.get("texture_overrides", []),
            "custom_compute": list((inventory.get("custom_compute") or {}).keys()),
        },
    }


def generate_geometry(profile, paths, resource_dir, *, mode="v3", shader_dir="shaders", copy_shaders=False, skin_probes=None):
    evidence = None
    if paths:
        evidence = inspect_captures(paths)
    if skin_probes:
        probe_ev, _, _, _ = inspect_skin_probes(skin_probes)
        evidence = merge_evidence(evidence, probe_ev) if evidence is not None else probe_ev
    header = (
        "; 生成的 v3 单次 PreSkin 几何配置（适配 [DX12Gates] descriptor_native_palette_views = 1，兼容 DXR 光追）。"
        if mode == "v3" else
        "; 生成的 legacy 几何配置（仅用于旧版 DLL 离线核对；开启 DXR 光追请改用 --mode v3）。"
    )
    sections = [header]
    trigger = profile["shader_model"]
    sections.append(f"[ShaderRegex_ArmDrawChain]\nshader_model = {trigger}\nCheckTextureOverride = ib")
    copied = set()
    emitted_preskins = {}

    for mesh in profile["meshes"]:
        label = mesh["name"]
        shader, position, blend = mesh["preskin"]
        if evidence is not None:
            matches = candidates(mesh, *evidence).get(mesh["ib"], [])
            if not any(row["instances"] == mesh["instances"] for row in matches):
                raise ValueError(f"{label} 缺少已确认的 IB 绘制证据")
            producers = [row["preskin"] for row in matches if row["preskin"]]
            if not any(p["cs"] == shader and p["srv_hashes"].get("0") == position
                       and p["srv_hashes"].get("1") == blend for p in producers):
                raise ValueError(f"{label} 缺少由目标 VB0 追溯到同次蒙皮 dispatch 的 t0/t1 证据")

        streams = mesh["streams"]
        preskin_key = (
            shader, position, blend,
            tuple(streams["Position"]), tuple(streams["Blend"]), tuple(streams["Texcoord"]),
        )
        group_label = emitted_preskins.get(preskin_key)

        sizes = []
        for part in ("Position", "Blend", "Texcoord"):
            name, stride = streams[part]
            size = (resource_dir / name).stat().st_size
            if not size or size % stride:
                raise ValueError(f"{name} 与顶点步长 {stride} 不符")
            sizes.append(size // stride)
            if group_label is None:
                sections.append(f"[Resource_{label}_{part}]\ntype = Buffer\nstride = {stride}\nfilename = {name}")
        if len(set(sizes)) != 1:
            raise ValueError(f"{label} 的三条顶点流顶点数不一致：{sizes}")
        vertex_count = sizes[0]
        pos_stride = streams["Position"][1]
        blend_stride = streams["Blend"][1]

        name, fmt = streams["Index"]
        code, _ = FORMATS[fmt]
        indices = [index for index, in iter_unpack("<" + code, (resource_dir / name).read_bytes())]
        if not indices or max(indices) >= vertex_count or len(indices) % 3:
            raise ValueError(f"{label} 的索引范围或拓扑不合法")
        sections.append(f"[Resource_{label}_Index]\ntype = Buffer\nformat = {fmt}\nfilename = {name}")

        threads = mesh.get("threads_x", 64)
        expected_groups = (vertex_count + threads - 1) // threads
        if "groups_x" in mesh and mesh["groups_x"] != expected_groups:
            raise ValueError(f"{label} 的蒙皮线程组数 {mesh['groups_x']} 与顶点数 {vertex_count} 所需 {expected_groups} 不一致")

        if group_label is None:
            group_label = label
            emitted_preskins[preskin_key] = group_label
            if mode == "v3":
                palette_slot = mesh.get("palette_slot", 2)
                shader_file, shader_rel = select_skin_shader(blend_stride, shader_dir)
                if copy_shaders and shader_file not in copied:
                    src = SKILL_SHADERS / shader_file
                    if not src.is_file():
                        raise ValueError(f"技能内置着色器缺失：{src}")
                    dst = resource_dir / shader_rel
                    dst.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(src, dst)
                    copied.add(shader_file)
                sections.append(
                    f"[TextureOverride_PreSkin_{group_label}]\n"
                    f"hash = {position}\n"
                    f"cs_hash = {shader}\n"
                    f"match_cs_t0_hash = {position}\n"
                    f"match_cs_t1_hash = {blend}\n"
                    f"cs_palette_srv_slot = {palette_slot}\n"
                    f"cs_preskin_palette_resource = Resource_{group_label}_LivePalette\n"
                    f"cs_preskin_output_resource = Resource_{group_label}_SkinnedOut\n"
                    f"cs_preskin_command_list = CommandList_PreSkin_{group_label}"
                )
                sections.append(f"[CommandList_PreSkin_{group_label}]\nrun = CustomShader_{group_label}_Skin")
                sections.append(
                    f"[CustomShader_{group_label}_Skin]\n"
                    f"cs = {shader_rel}\n"
                    f"cs-t0 = Resource_{group_label}_Position\n"
                    f"cs-t1 = Resource_{group_label}_Blend\n"
                    f"cs-t2 = Resource_{group_label}_LivePalette\n"
                    f"cs-u0 = Resource_{group_label}_SkinnedOut\n"
                    f"dispatch = {expected_groups}, 1, 1"
                )
                sections.append(
                    f"[Resource_{group_label}_SkinnedOut]\n"
                    f"type = RWStructuredBuffer\n"
                    f"stride = {pos_stride}\n"
                    f"array = {vertex_count}\n"
                    f"compute_scope = command_list\n"
                    f"compute_full_write = 1"
                )
            else:
                skin = (f"[TextureOverride_PreSkin_{group_label}]\ncs_hash = {shader}\nmatch_cs_t0_hash = {position}"
                        f"\nmatch_cs_t1_hash = {blend}\ncs-t0 = Resource_{group_label}_Position\ncs-t1 = Resource_{group_label}_Blend")
                if "count_offset" in mesh:
                    skin += (f'\noriginal_vertex_count_offset = {mesh["count_offset"]}'
                             f'\nhandling = skip\ndispatch = {expected_groups}, 1, 1')
                sections.append(skin)

        sections.append(f"[TextureOverride_{label}Draw]\nhash = {mesh['ib']}\nmatch_indexed_draw = 1\n"
                        f"match_first_index = {mesh['first']}\nmatch_index_count = {mesh['count']}\n"
                        f"match_instance_count = {mesh['instances']}\nhandling = skip\n"
                        f"ib = Resource_{label}_Index\nvb1 = Resource_{group_label}_Texcoord\n"
                        f"vb2 = Resource_{group_label}_Blend\ndrawindexed = {len(indices)}, 0, 0")
    return "\n\n".join(sections) + "\n"


def stage_meshes(profile, mod, output):
    inventory = mod_inventory(mod, profile.get("ini"))
    namelist, read_bytes = read_mod_entries(mod)
    files = {name.casefold(): name for name in namelist}
    source_meshes = {mesh["section"]: mesh for mesh in inventory["meshes"]}
    prefix = PurePosixPath(inventory["ini"]).parent
    targets = {}
    staged_summary = {}
    for mesh in profile["meshes"]:
        source_mesh = source_meshes[mesh["dx11_section"]]
        mesh_prefix = PurePosixPath(source_mesh.get("ini", inventory["ini"])).parent
        active_prefix = mesh_prefix if mesh_prefix != PurePosixPath(".") else prefix
        for part, name in mesh["source_streams"].items():
            clean = name.replace("\\", "/").lstrip("/")
            candidates_keys = [
                str(active_prefix / clean).lstrip("/").casefold(),
                clean.casefold(),
            ]
            entry_key = next((k for k in candidates_keys if k in files), None)
            if entry_key is None:
                raise ValueError(f"原 Mod 缺少网格文件：{name}")
            data = read_bytes(files[entry_key])
            dst_stream = mesh["streams"][part][0]
            if dst_stream in targets and targets[dst_stream] != data:
                raise ValueError(f"多个网格共享输出流路径 {dst_stream} 但源内容不同")
            targets[dst_stream] = data

        destination, dst_format = mesh["streams"]["Index"]
        source_file_key = str(active_prefix / source_mesh["index_file"]).lstrip("/").casefold()
        if source_file_key not in files:
            source_file_key = source_mesh["index_file"].lstrip("/").casefold()
        code, _ = FORMATS[source_mesh["index_format"]]
        indices = [index for index, in iter_unpack("<" + code, read_bytes(files[source_file_key]))]
        index_mode = mesh.get("index_mode", "auto")
        all_zero_base = all(base == 0 for _, _, base in source_mesh["draws"])
        if index_mode == "auto":
            use_convert = all_zero_base and (
                source_mesh.get("has_branch_overlap") or source_mesh.get("has_index_gaps")
            )
            index_mode = "convert" if use_convert else "pack"
        draw_map = []
        if index_mode == "convert":
            if not all_zero_base:
                raise ValueError(f"{mesh['name']} 含非零 base_vertex，不能使用原位 convert 模式")
            out_indices = indices
            for count, start, base in source_mesh["draws"]:
                draw_map.append({"orig": [count, start, base], "staged": [count, start, 0]})
        elif index_mode == "pack":
            if not source_mesh["draws"]:
                raise ValueError(f"{source_mesh['index_file']} 没有可用于拼接的 drawindexed 分段")
            out_indices = []
            cursor = 0
            for count, start, base in source_mesh["draws"]:
                out_indices.extend(index + base for index in indices[start:start + count])
                draw_map.append({"orig": [count, start, base], "staged": [count, cursor, 0]})
                cursor += count
        else:
            raise ValueError(f"未知的 index_mode：{index_mode}（可选 auto / convert / pack）")

        staged_summary[mesh["name"]] = {
            "index_mode": index_mode,
            "index_format": dst_format,
            "index_entries": len(out_indices),
            "draws": draw_map,
        }

        if dst_format == "r16_uint" and max(out_indices) > 65535:
            raise ValueError(f"{mesh['name']} 最大顶点索引为 {max(out_indices)}，超过 r16_uint 上限 65535，请改为 r32_uint")
        output_format, _ = FORMATS[dst_format]
        packed_bytes = pack(f"<{len(out_indices)}{output_format}", *out_indices)
        if destination in targets and targets[destination] != packed_bytes:
            raise ValueError(f"索引输出路径冲突：{destination}")
        targets[destination] = packed_bytes

    for name in targets:
        path = PurePosixPath(name)
        if path.is_absolute() or len(path.parts) < 2 or ".." in path.parts or "\\" in name or (output / name).exists():
            raise ValueError(f"资源路径有误或已存在：{name}")
    for name, data in targets.items():
        path = output / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
    return staged_summary


def match_character_profile(inventory, profile_data, skin_id=None):
    """基于角色皮肤指纹库（Character -> Skins[] -> Parts[]）免抓帧自动匹配 DX12 绑定。"""
    skins = profile_data.get("skins") or []
    if skin_id:
        skins = [
            s for s in skins
            if s.get("skinId", "").lower() == skin_id.lower()
            or s.get("displayName", "").lower() == skin_id.lower()
            or any(a.lower() == skin_id.lower() for a in (s.get("aliases") or []))
        ]
    best_skin = None
    best_matches = {}
    best_score = -1

    for skin in skins:
        matches = {}
        score = 0
        parts = skin.get("parts") or []
        for mesh in inventory.get("meshes", []):
            dx11_hash = (mesh.get("dx11_hash") or "").lower()
            m_first = mesh.get("first")
            m_count = mesh.get("count")
            cands = []
            for part in parts:
                known = [h.lower() for h in (part.get("knownDx11Hashes") or [])]
                for rng in (part.get("ranges") or []):
                    r_first = rng.get("firstIndex")
                    r_count = rng.get("indexCount")
                    if (dx11_hash and dx11_hash in known) or (r_first == m_first and r_count == m_count):
                        preskin = part.get("preSkin") or {}
                        cands.append({
                            "source": "character_profile",
                            "character": profile_data.get("id"),
                            "skin": skin.get("skinId"),
                            "skin_name": skin.get("displayName"),
                            "part_id": part.get("partId"),
                            "subpart": rng.get("subpartName"),
                            "ib": part.get("dx12IbHash"),
                            "first": r_first,
                            "count": r_count,
                            "instances": rng.get("instances", 1),
                            "preskin": [
                                preskin.get("csHash", ""),
                                preskin.get("t0PositionHash", ""),
                                preskin.get("t1BlendHash", ""),
                            ] if preskin else [],
                        })
            if cands:
                matches[mesh["section"]] = cands
                score += len(cands)
        if score > best_score:
            best_score = score
            best_skin = skin
            best_matches = matches
    return best_skin, best_matches


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="action", required=True)
    report = sub.add_parser("report", help="扫描原 Mod（ZIP 或目录，支持多 INI 联合扫描）并列出抓帧或角色皮肤指纹候选")
    report.add_argument("mod", type=Path)
    report.add_argument("--ini", help="仅扫描指定名称的 INI；省略时自动联合盘点包内所有非 disabled 的 INI")
    report.add_argument("--character-profile", type=Path, help="可选：传入角色皮肤指纹 JSON（如 remielle.json），免抓帧自动匹配 DX12 IB/PreSkin")
    report.add_argument("--skin", help="可选：配合 --character-profile 指定目标 skinId（省略时自动按最大匹配度选择皮肤）")
    generate = sub.add_parser("generate", help="用人工确认的 JSON 映射生成 v3 或 legacy 几何配置（自动按顶点流去重 PreSkin）")
    generate.add_argument("profile", type=Path)
    generate.add_argument("--resources", type=Path, required=True)
    generate.add_argument("--mesh", action="append", help="仅生成此名称的几何段，可多次指定")
    generate.add_argument("--mode", choices=("v3", "legacy"), default="v3",
                          help="默认 v3（单次 PreSkin，兼容 DXR 与 NativePaletteViews）；legacy 为旧版二次 Dispatch")
    generate.add_argument("--shader-dir", default="shaders", help="v3 模式下通用蒙皮 .cso 的相对目录（默认 shaders）")
    generate.add_argument("--copy-shaders", action="store_true", help="自动复制所需通用蒙皮 .cso 到 --resources 目录")
    stage = sub.add_parser("stage", help="从原 Mod 压缩包或目录准备网格文件（自动识别分支重叠或索引空隙并原位转换）")
    stage.add_argument("profile", type=Path)
    stage.add_argument("mod", type=Path)
    stage.add_argument("--out", type=Path, required=True)
    stage.add_argument("--offsets-out", type=Path, help="可选：输出原/新 drawindexed 偏移映射 JSON")
    automap = sub.add_parser("auto-map", help="基于运行时 skin_probe.json 自动匹配 DX11 原 Mod 并输出 v3 映射 profile JSON")
    automap.add_argument("mod", type=Path)
    automap.add_argument("--ini", help="可选：仅扫描指定名称的 INI")
    automap.add_argument("--skin-probe", type=Path, nargs="+", required=True, help="capture_dx12.py skin-probe 导出的 JSON 文件")
    automap.add_argument("--shader-model", default="ps_6_0", help="ShaderRegex 触发着色器模型（默认 ps_6_0）")
    automap.add_argument("--out", type=Path, required=True)
    for command in (report, generate):
        command.add_argument("--capture", type=Path, nargs="+", default=[])
        command.add_argument("--skin-probe", type=Path, nargs="+", default=[], help="可选：capture_dx12.py skin-probe 导出的 JSON 文件")
        command.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    if args.action == "stage":
        summary = stage_meshes(json.loads(args.profile.read_text(encoding="utf-8")), args.mod, args.out)
        if args.offsets_out:
            args.offsets_out.parent.mkdir(parents=True, exist_ok=True)
            args.offsets_out.write_text(json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        return
    if args.action == "auto-map":
        mapped = auto_map_mod(args.mod, args.skin_probe, ini_name=args.ini, shader_model=args.shader_model)
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text(json.dumps(mapped, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        return
    paths = captures(args.capture)
    if args.action == "report":
        result = mod_inventory(args.mod, args.ini)
        evidence = inspect_captures(paths)
        preskin_meta = {}
        shader_layouts = {}
        if args.skin_probe:
            probe_ev, preskin_meta, shader_layouts, _ = inspect_skin_probes(args.skin_probe)
            evidence = merge_evidence(evidence, probe_ev)
        profile_matches = {}
        matched_skin = None
        if args.character_profile:
            profile_data = json.loads(args.character_profile.read_text(encoding="utf-8"))
            matched_skin, profile_matches = match_character_profile(result, profile_data, args.skin)
            if matched_skin:
                result["matched_character_profile"] = {
                    "characterId": profile_data.get("id"),
                    "characterName": profile_data.get("displayName"),
                    "skinId": matched_skin.get("skinId"),
                    "skinName": matched_skin.get("displayName"),
                    "gameVersion": matched_skin.get("gameVersion"),
                }
        for mesh in result["meshes"]:
            capture_cands = candidates(mesh, *evidence)
            if preskin_meta or shader_layouts:
                for rows in capture_cands.values():
                    for row in rows:
                        ps_hash = row.get("ps") or ""
                        if ps_hash and ps_hash in shader_layouts:
                            lay = shader_layouts[ps_hash]
                            row["ps_srv_layout"] = {
                                "source": lay.get("source"),
                                "srv_texture2d_slots": lay.get("srv_texture2d_slots"),
                                "srv_texture_slots": lay.get("srv_texture_slots"),
                                "srv_buffer_slots": lay.get("srv_buffer_slots"),
                            }
                        prod = row.get("preskin")
                        if prod:
                            meta = preskin_meta.get((row.get("capture"), prod.get("call"), prod.get("cs")))
                            if meta:
                                row["inferred_preskin"] = meta.get("inferred")
                                if meta.get("palette_producer"):
                                    row["palette_producer"] = meta.get("palette_producer")
            prof_cands = profile_matches.get(mesh["section"], [])
            merged = dict(capture_cands)
            for pc in prof_cands:
                ib = pc.get("ib") or "unknown"
                merged.setdefault(ib, []).insert(0, pc)
            mesh["dx12_candidates"] = merged
            if prof_cands:
                mesh["profile_matches"] = prof_cands
                mesh["state"] = "命中角色皮肤指纹（免抓帧）"
            elif capture_cands:
                mesh["state"] = "待核对候选"
            else:
                mesh["state"] = "缺少抓帧证据"
        result["capture_count"] = len(paths)
        result["skin_probe_count"] = len(args.skin_probe)
        result["unresolved"] = [
            "DX12 蒙皮与绘制的关联、1-bone/4-bone Blend 步长确认、材质槽位和光追实机验收"
        ]
        if result["texture_overrides"]:
            result["unresolved"].append(
                f"含 {len(result['texture_overrides'])} 个纯材质/贴图覆盖段（无几何替换），可结合 skin_probe 静态 DXIL ps_srv_layout 区分主色槽与阴影/轮廓槽"
            )
        if result["custom_compute"]:
            result["unresolved"].append("自定义计算的骨骼输入、帧内执行顺序、compute_full_write=1 与耗时预算（<0.5ms）")
        if result["duplicate_sections"]:
            result["unresolved"].append(f"原 INI 含重复段名：{result['duplicate_sections']}，移植前须人工合并核对")
        if result.get("duplicate_globals"):
            result["unresolved"].append(
                f"检测到重复或跨 INI 同名全局变量：{result['duplicate_globals']}，合并至单份 port_v2.ini 时须去重 [Constants] 声明"
            )
        output = json.dumps(result, ensure_ascii=False, indent=2) + "\n"
    else:
        profile = json.loads(args.profile.read_text(encoding="utf-8"))
        if args.mesh:
            profile["meshes"] = [mesh for mesh in profile["meshes"] if mesh["name"] in args.mesh]
            if {mesh["name"] for mesh in profile["meshes"]} != set(args.mesh):
                raise ValueError("有 --mesh 名称未找到")
        output = generate_geometry(
            profile, paths, args.resources,
            mode=args.mode, shader_dir=args.shader_dir, copy_shaders=args.copy_shaders,
            skin_probes=args.skin_probe or None,
        )
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(output, encoding="utf-8")


if __name__ == "__main__":
    main()
