# Project Bunny DX12 Mod 实机排障与修复知识库

> **定位**：长期维护的工程排障知识库，沉淀《绝区零》DX11 Mod 转换到 DX12（Converter V4）过程中的真实实机缺陷、取证手段、根因规律与**通用无硬编码修复方案**。  
> **原则**：拒绝按角色/作者名打特判补丁；每个案例都必须抽象出底层渲染/INI/资产不变量，沉淀为 V4 编译器通用 Pass 与合成回归单测。

---

## 快速症状索引

| 编号 | 典型实机症状 | 根因分类 | 解决状态 | 代表样本 |
| :---: | :--- | :--- | :---: | :--- |
| **KB-001** | 跨部件角色下半身肤色、黑丝、鞋子或背发贴图错乱/缺失，但前半身正常 | 跨部件重定位贴图误屏蔽宿主 `SiblingTextures` | 已根治 (`3c6007b`) | `[LL] Vivian` |
| **KB-002** | 头发/身体出现异常亮白线条或灰白条纹、高光/AO 发反，换色与漫反射正常 | 旧版 XXMI 作者写反 `LightMap` / `MaterialMap` + `learned-dx11.json` 误学锁死 | 已根治 (`94ae793`) | `[LL] Vivian`、`yzmodori.zip` |
| **KB-003** | 特定皮肤反虚化透明/贴图槽位错位（如 `ps-t3..t6` 偏移到 `ps-t4..t7`） | 运行时 `$pb_censor` 启发式猜测不稳，缺少抓帧静态槽位真值 | 已根治 (`a00dac2`) | 含反虚化偏移的皮肤部件 |
| **KB-004** | 3D 角色转换后黑屏/报错或 2D 切换菜单图标/滑块被误裁剪消失 | 3D 绘制残留 DX11 `ps-u*` UAV 绑定；非 `t100` 的 `Draw_2D.hlsl` 被误判剪枝 | 已根治 (`178215a`) | 带 2D 交互菜单的多套皮肤 |
| **KB-005** | 大世界实机黑丝/薄纱发黑、失去透肉层次或 CBV 材质参数失效 | 角色界面与大世界 shader 槽位差异、CBV Patch 管线与 `u32 -> blend32` 格式兼容 | 已根治 (`e9b93cf`) | 丝袜 / TTL 薄纱 Mod（详见专项复盘） |
| **KB-006** | 条件分支内贴图漏刷、PureTex 守卫误刷、或非 RabbitFX Mod 多发 `RfxDraw` | IR 降低/发射阶段的状态汇聚与依赖判定过宽或漏合并 | 已根治 (`ff6de67`) | `roxy`、`dracaene`、多分支皮肤 |
| **KB-007** | 2D 交互菜单某分页滑块位置与鼠标点击坐标严重错位偏移 | 多着色器 2D UI `CustomShader` 仅取单一 `vs` 文件覆盖 `ps`，丢失独立 `ps`（如 `shape_menu.hlsl`） | 已根治 (`29b0e65`) | `sweater_dracaene_fe899`（Page 3） |
| **KB-008** | 2D 菜单调色/肤色滑块无效果，或拉动进度条整人变黑 `(0,0,0,0)` | `Resource\PB\*` 带 `alias_scope = draw` 捕获为空 + DX12 Compute UAV 不支持写 `copy_desc`/别名贴图 | 已根治 (`29b0e65`, `827dcee`) | `sweater_dracaene_fe899`（毛衣/高跟鞋/肤色） |
| **KB-009** | 丝袜正常但鞋子/鞋头或后续子绘制变灰、变棕（场景不同发色不同） | 高槽位 MatCap 备份/还原被剥离导致丝袜 MatCap `2darray` 泄漏到后续子绘制，且直接槽位误经 `GlowMap` 触发多余 `SetTextures` | 已根治 (`f7fdd02`) | `eldreda-sunbringer-night-vine-4.2`（鞋子） |
| **KB-010** | 角色界面与战斗丝袜透肉正常，但大世界丝袜变厚黑/暗灰不透肉 | DX11 `ShaderRegex` 强切 `MatRow 1` 至 MatCap slice `7.0` 并绕过 `< 50.0` 门控，配套 `CbvPatchCompute` 未改写 `cb4[11].x` | 已根治 (`f7fdd02`) | `eldreda-sunbringer-night-vine-4.2`（大世界丝袜） |
| **KB-011** | 角色界面单面斗篷/裙摆背面正常，但从正面看内侧变成原版角色贴图（大世界与战斗正常） | `pb_core.ini` 的 `if ps == 2`（`ShaderOverride_PS_CharOutline`）分支漏绑 `ps-t2`（Diffuse）与 `ps-t3`（LightMap） | 已根治 (`f7fdd02`) | `eldreda-sunbringer-night-vine-4.2`（角色界面斗篷内侧） |
| **KB-012** | 形态切换键（如 `↓`/`i`）无响应，且战斗开大自动切形态后无法自动还原回常态 | 瞬态触发标志（如 `$ult_active`）因含 `active` 被全局广播到全部绘制段，锁死 `== 0` 热键条件并破坏 `[Present]` 边沿回退 | 已根治 (`0a4d5ac`) | `ye_shunguang_crimson_moon_white_plume_base_ver_34` |
| **KB-013** | 纯贴图换脸键（如 `0`）失效，或角色多段头发切色撕裂（中间白发、两侧原版深棕） | `run = CommandListSkinTexture` 连续 IB 触发组被丢弃，后续共享 `this =` 贴图段未关联全部 IB 部位（且沿用他角色段名时语义兜底落空） | 已根治 (`0a4d5ac`) | `ye_shunguang_crimson_moon_white_plume_base_ver_34`（Face / Hair / Part4 / Part7） |
| **KB-014** | 含 2D 交互菜单的 Mod 在 V4 转换校验阶段报「引用了未定义的资源」直接阻断 | 作者漏打包可选 UI 装饰图（如 `Header.png`/`Footer.png`），打包阶段删去了缺失文件 `[Resource*]` 但降低阶段仍按已知资源发射 `ps-t100 = Resource...` | 已根治 (`4268604`) | `林德维恩婚纱.zip`（`UIHeader` / `UIFooter`） |
| **KB-015** | 跨部件 `so0` 借用角色下半身/手臂/躯干错显原版水手服贴图，或分发贴图高光/AO 反相 | `Legs` 等 `so0` 合并消费者未绑定自身 `Diffuse` 且未从 `Body` 生产者继承纠偏贴图；`allClassicTexByHash` 分发的 `ps-t5`/`ps-t6` 未触发通道互换纠偏 | 已根治 (`fc7685e`) | `yzmodori.zip`（浮波柚叶 `Legs` / `Accessory`） |
| **KB-016** | 含 `$\RabbitFX\RabbitFXFilter` 条件的 Mod 转换校验直接报未定义外部命名空间变量阻断 | `DrawLoweringPass.LowerIfChain` 中和外部库变量后仍复用旧的 `branch.ConditionAst`，把已中和的 `ps != 2` 覆写回原始 `$\RabbitFX\RabbitFXFilter` | 已根治 (`aa61301`) | `remielle_og_variant_seraphic_sin_v02_nsfw.rar` |
| **KB-017** | 含 `VbStream` 形态/滑块计算着色器的角色 Mod 全部 UI 开关与滑块无反应、模型退回纯原版 | `V4AssetPackager` 重复输出 `filename =` 静态缓冲覆盖 `RWBuffer`；且 DX12 `= copy` 对 `RWBuffer` 创建无 `ALLOW_UNORDERED_ACCESS` 的只读快照致 `cs-u5` 报 `binding_unavailable`、`PreSkin` 未发布 `SkinnedOut` | 已根治 (`f3be158`) | `lindverneskintoggle_og_foresta_cf170.zip`（林德薇恩 `晴夜闲游`） |
| **KB-018** | 启用临时切小 IB/VB1 保存恢复（`ref ib`/`ref vb1`）的皮肤后，衣服可见但身体/腿/鞋子整块消失 | DX12 运行时 `ResourceSave = ref ib/vb1` 传入 `boundAllocation=nullptr` 对 Mod 自建上传缓冲查表失败置空，后续 `ib = ResourceSave` 无法恢复主 IB 导致身体与鞋子越界消失；且 `DrawLoweringPass` 误删 `vb1 = ref ResourceSave` | 已根治 (`f3be158`) | `lindverneskintoggle_og_foresta_cf170.zip`（`BodyA` / `BodyB` / `CommandListq1ac9808228ec`） |
| **KB-019** | 含纯贴图换脸/覆写段的 Mod 在 V4 IR 校验阶段报「引用了未定义的资源段 `*IB`」拦截 | 作者删除 `[Resource*IB]` 将部件改为纯贴图覆写但残留了 `ib = Resource*IB`；`GeometryMergePass` 未过滤未定义 IB 导致误判为 3D 几何并生成空 `handling = skip` | 已根治 (`0ce11d5`) | `eldreda_sunbringer_-_hot_maid_v11_702ee.rar`（Face） |
| **KB-020** | 按 `/` 可弹 2D 菜单但角色保持 100% 原版、所有修改不生效（且无 `binding_unavailable` 刷屏） | 形态计算着色器源位置缓冲声明为 `R32_UINT / stride = 4`，V4 误将 `SkinnedOut` 生成为 `stride = 4`、`array = 10×` 顶点数，且 `CommandList_PreSkin_*` 残留 `vb2`/`handling = skip`/`draw =` | 已根治 (`3516fe9`) | `Lindverne Silver Tide full ver 4.1.rar`（林德薇恩默认皮肤） |
| **KB-021** | 含弹性裙摆/防穿模实时骨骼解算 CS 的 Mod 转换后裙摆顶点乱飞、物理骨骼不跟随 | `BonePaletteRewriteCompute` 原先仅识别 `Buffer<float4>`/`RWBuffer<float4>` 且未递归扫描 `if` 守卫（如 `if $rq_skirt_ran == 0`），导致 `StructuredBuffer<BoneMat>`（48B）骨骼重写 CS 被误剪枝 | 已根治 (`3516fe9`) | `remielleracequeen.zip`（蕾米埃尔赛车女郎 `CustomShaderRQSkirtBones`） |
| **KB-022** | 按快捷键切换隐藏原版部位（如尾巴/配饰）无效、该部位始终处于隐藏状态 | `IsSkipOnly` 仅含 `if $var == 1 / handling = skip / endif` 的条件隐藏段被跳过降低并硬编码输出为无条件 `handling = skip` | 已根治 (`70a3010`) | `jufufu_casual_v112.zip`（橘福福 `Alt + ↑` 尾巴切换） |
| **KB-023** | 含两阶段面部实时表情重映射（`copy vb0` + `Recover` + `Apply`）的换头/换脸 Mod 被拦报「包含自定义 HLSL 着色器（Recover）」 | `PreSkinChainBuilder` 先于 `V4SemanticAnalyzer` 运行并单独吃掉后半段 `Apply` 着色器，导致前半段 `Recover` 落单无法被 `LiveMorphRetargetPipeline` 配对 | 已根治 (`fdddfe8`) | `lindremi.rar`（蕾米埃尔换林德薇恩头 `CustomShaderLRRecover/Apply`） |
| **KB-024** | 跨部件 `copy so0` 借用绘制部位（如上衣/裙摆）严重爆面撕裂，但手臂/头发等宿主部位正常 | V4 将 `BorrowedSo0Draws` 直接展平进主 Draw `Operations` 却漏发生产者 `vb0/vb1/vb2/vb3` 绑定且未套用借用段独立 `DrawRemap`，导致借用 IB 索引错读宿主顶点流 | 已根治 (`5b7b880`) | `星见雅-歌手服.7z`（`MiyabiArms` 借用 `MiyabiBody`） |
| **KB-025** | 原版热键条件为死变量 `$active == 0` 的 Mod 在转换后所有快捷键均在角色站场时完全失效 | `PresentAndControlFlowPass.ReplaceDeadActiveNodes` 跳过 `== 0` 落入 `IniBinaryExpr` 递归分支，将 `$active == 0` 误改写为倒置条件 `$pb_active > 0 == 0` | 已根治 (`5b7b880`) | `星见雅-歌手服.7z`（`Alt+1/2/5/6`、`F`） |
| **KB-026** | 多配色皮肤按切换键（如 `Y`）无任何变化，且非 RabbitFX 部位的辅助换图段保留裸 `ps-t3` | `V4AssetPackager.CopyAsset` 按 `checkSameLength` 仅比对字节数，将不同子目录同分辨率同大小的 BC7 DDS 误判为同一文件覆写；3D-only 辅助 `CommandList` 写 `ps-t3..t6` 被误判为 `HelperUi` | 已根治 (`fc39dbe`) | `艾莲-og清凉-贴图错误.7z`（`GreatWhite` / `Megalodon`） |
| **KB-027** | 早期 `this =` 多文件 Mod 的 `Hair`（含兔耳等头饰）错显原版贴图或杂色条纹，而 `Body`/`Legs` 正常 | 角色指纹 `Hair` 缺失与 `Legs` 共用的 DX11 贴图哈希（`knownDx11TextureHashes = null`），导致 `AllClassicTexByHash` 未将共享图集分发给 `HairA`/`HairB` | 已根治 (`fc39dbe`) | `nsfw__ddeb6.rar`（耀嘉音 `Hair` 共用 `Legs` 图集） |
| **KB-028** | DBMT 导出的多子部件 Mod（如 `BodyA`/`BodyB` 各自带独立贴图）整体退回原版贴图（如胸口多出原版白布片），且预警十余个未命中纯贴图段 | V4 `IniParser` 丢弃了 `TextureOverride` 段内 DBMT 元数据注释（`; <ibHash>-<count>-<first>-<Slot>.dds`），导致 `AttachClassicXxmiSiblingTextures` 子部件关联落空，且多子部件多哈希又被 `AllClassicTexByHash` 安全网跳过 | 已根治 (`24f56f3`) | `维琳娜时装-og清凉-贴图错误.7z`（`VeSkin.ini` `BodyA`/`BodyB`） |
| **KB-029** | 早期 Mod 进游戏后角色整张脸变成纯黑空洞（身体/头发正常） | `CommandListSkinTexture` 顺序关联将紧随其后的 `this = null` 特效隐藏段或跨部位 `BodyGlow` 发光图错挂到 `Face`；且纯贴图覆写调用的 `this =` 辅助 `CommandList` 未降为 `Resource\PB\*` | 已根治 (`bb268fe`) | `朱鸳-清凉尻-Hazeker.7z`、`简-Exce - JaneDoe.7z` |
| **KB-030** | 带 `namespace` 与倒计时防抖（`post $active = $active - 1`）的 Mod 进游戏后全部切换热键完全无反应 | `ExtractTopLevelFlagAssignments` 仅放行 `if DRAW_TYPE == 1` 却把 `elif DRAW_TYPE == 1` 视为阻塞丢弃 `$active = 2`；`FilterHoistableActiveFlags` 规则 3 未排除 `[Present]` 自身自减赋值（`LHS == $flag`），将 `$ns_*_active` 从广播标志中剔除 | 已根治 (`435172d`) | `维琳娜-母蕴.7z`（`VelinaDiplomat.ini`） |
| **KB-031** | 多发型变体（14 组）切换失效、默认发型缺贴图/不绘制，且独立子 INI 的 RabbitFX 呼吸发光丢失 | `ExtractVbVariants` 抹除复合 `DRAW_TYPE == 1 && $var` 条件；外层 `drawindexed = auto` 缺显式 draw 分支漏绘；非穷举 `if` 污染 `CollectPreFirstDrawBoundPsSlots` 屏蔽同级贴图；独立子 INI 附加型 RabbitFX 覆写未匹配/内联到 3D 绘制 | 已根治 (`70e1391`) | `星见雅-虚狩套[增加切换]v1.zip`（`Miyabi.ini` / `MiyabiFX.ini`） |
| **KB-032** | 胸口异形网格穿模，原版头角与后脑发夹错乱 | `V4SemanticAnalyzer` 仅扫顶层 `sec.Statements` 未递归 `if` 块，漏检条件触发的自定义 LBS 蒙皮部件导致回退错用 `Body` 缓冲 | 已根治 | `sunbringerlindvernebunny_5067c_-5aVoR8.7z`（林德薇恩逆兔女郎 `Part3`） |
| **KB-033** | 跨部件 `so0` 借用角色严重建模炸裂；修好建模后全身与头发仍错显原版贴图 | `RedirectPureSo0BorrowedDrawsToProducerPart` 未识别经 `run = CommandList...` 间接绘制的混合借用段且把纯贴图占位段计入 `occupiedPartIbs`；`FlushesSetTextures` 误将 `if CommandListSlotFix !== null` 条件分支内 `SetTextures` 当作无条件刷新 | 已根治 | `浮波柚叶 处男杀手.zip`（`Yuzuha.ini`） |
| **KB-034** | 皮肤 Mod 仅法线生效，身体主贴图/光照图/材质图全部回退原版导致 UV 错位花屏 | `profiles/yuzuha-ukinami.json` 皮肤 `晴空化狸` 缺失 `Body` 6 个 DX11 贴图哈希（`ps-t3`/`t5`/`t6` 及其 `.1024` 变体） | 已根治 | `Yuzuha_C1-yyzj-.rar`（浮波柚叶 `晴空化狸`） |
| **KB-035** | 跨部件 `vs-cb1` 借用角色腰部出现锐利水平明暗色差接缝；保留原地绘制后下半身消失或位置偏移 | V4 `CrossPartBorrowPass` 将 `vs-cb1` 借用绘制整体重定位到源部件导致 `ps-cb*` 着色器不一致；原地保留后 `d3d12.dll` 图形 `vs-cb*` 绑定漏查跨 Draw/同命令列表拷贝快照致回退空 CBV | 已根治 | `[LL] Vivian下半身肤色出错，发色出错.zip`（薇薇安默认皮肤） |
| **KB-036** | 切换回原皮/泳装皮时头发炸裂成尖锐三角面，黑皮下角色全身高频剧烈振动 | 共享部位跳过 Mod PreSkin 时 `gPreSkinOutputResizeCache` 未抑制旧重定向；多部件合并骨架 `$v4_sa0_done` 与跨部件并发蒙皮造成帧间抢写振荡 | 已根治 | `[LL] Remielle Ultimate Alpha - LEWDHAND Ver.zip`（蕾米埃尔） |
| **KB-037** | 含删减模块/遗留 `run = CommandList*` 的 Mod 在 V4 转换校验阶段报「引用了未定义的 CommandList」直接阻断 | 源 INI 保留了指向已删段或未打包外部辅助段的 `run = CommandList...`，`DrawLoweringPass` 未在降低阶段对未定义调用剪枝 | 已根治 | `德蕾琪娜.7z`、`[幽魂小猫]柚叶 恶魔之心 H.7z` |
| **KB-038** | 2D 交互菜单（如按 `H` 弹出）被缩成一个约 `52×52` 像素的粉色小方块而非正常竖版菜单 | 同屏存在绑定 `vb0` 的 `[Present]` Mod 使 `DX12PresentProgram` 回退到 `RunRegisteredCustomShaderElement`；该路径跳过了 `[CustomShader]` 内的 `SetShaderConstant`（`x87~w87`）、变量/控制流及 `post clear`，沿用了其他 Mod 残留的 `IniParams[87]` | 已根治 | `[幽魂小猫]柚叶 恶魔之心 H.7z`（浮波柚叶 `Menu.png`） |
| **KB-039** | 实战触发专武效果时肩膀/锁骨红白爆亮，披风缺发光 | `ZzmiSlotTargetRegex` 漏放行 `WengineFx*`/`GlowGradient`/`GlowMap*`，`Dx11ConverterIr` 未映射到 `ps-t7` | 已根治 | `挽昼 林德薇恩-HC`、`挽昼 艾尔妲-HC` |
| **KB-040** | 林德薇恩裙底背面呈纯品红 `#FF00FF` | `BodyC` 半透明蕾丝着色器 `ps-t5` 非标准 LightMap；`pb_core.ini` 3 槽兜底条件过宽 | 已根治 | `挽昼 林德薇恩-HC`（`BodyC`） |
| **KB-041** | HC 系列按 `Ctrl+Alt+1/2/3` 不显示按键提示菜单，`$help == 1` 子热键盲操 | V4 未转译 DX11 `CommandList\ZZMIv1\PrintText` 纯文本菜单 | 已根治 | `德蕾琪娜-HC`、`林德薇恩-HC`、`艾尔妲-HC` |
| **KB-042** | 纯 Skip 隐藏包热键失效；抓帧合并顶占原语义部位名 | `V4DrawEmitter` 纯 Skip 段漏写 `$pb_active = 1`；`MergeSkinPreservingHistory` 允许新 IB 抢占旧 IB 语义名 | 已根治 | `部件-蕾米埃尔-隐藏武器的翅膀` |
| **KB-043** | 彩虹变色 Mod 被拦截：`v3-unresolved-namespace-var`（`$\Time\DeltaTime`） | DX12 无 DX11 外部时间插件命名空间 | 已根治 | `部件-伊德海莉-七彩触手` |
| **KB-044** | 骨骼驱动鞋跟弹簧物理 CS 被剪枝导致位置缓冲断链 | DX11 `cs-t1 = ref vs-t0` 需改写对接 DX12 PreSkin 原生 64B 骨骼调色板 `Resource_Body_LivePalette` | 已手工移植范式沉淀 | `知更鸟.zip`（伊德海莉穆勒鞋后跟物理） |
| **KB-045** | 仪玄拆分包（主体+头发+`skiphulu`）转后主体/头发缺贴图，且后腰残留黑色半椭圆（葫芦内胆） | `profiles/yixuan.json` 默认皮肤缺 `Body`/`Hair`/`Part3` DX11 贴图哈希，且漏收静态葫芦内胆 `HuluInner`（`ceb9021f`，对应 `HULU1`/`HULU2`） | 已根治 | `Yixuan Divine Bird`（3 包独立导入） |
| **KB-046** | 角色界面与战斗界面头发边缘出现鲜红描边线条（大世界正常，3 个头发差分仅 2 个中招） | `DrawLoweringPass` 将原始槽位恢复 `ps-t3 = ref Resource231T3` 误晋升为 `Resource\PB\Diffuse`，导致 `ps == 2` 描边 Pass 将原版 `ps-t3`（LightMap 红通道）串槽塞进 `ps-t2`（描边 Diffuse） | 已根治 | `Eldreda Sunbringer Night Vine full ver 4.2.zip` |
| **KB-047** | 上身胸口爆模拉丝成尖锐三角面，而下身/裙摆/头发/武器正常 | 源上身 IB 段仅写 `ResourceBodyVB = copy vb0` 且注释掉全部 `drawindexed`，被下身 IB 段中段借用；`Dx11ProfileMatcher` 未扫描 IB 段内的 `copy\|ref vb0` 别名，漏生成上身 PreSkin 致借用绘制错读下身顶点 | 已根治 | `daisymeow_miyabi_elegant_gown_-_simple_toggle_bc85d.zip`（星见雅） |
| **KB-048** | 含 `namespace = ZZMI\*` 自定义子 INI 的 Mod 转换报错「调用了未定义的段落 `[CommandList_ns_ZZMI_*]`」 | `PreSkinPlanAssemblyPass.BuildUnifiedReachabilityClosure` 用 `!sec.Name.Contains("ZZMI")` 误过滤了扁平化后的 Mod 自建 `CommandList_ns_ZZMI_*` | 已根治 | `sunbringerdracaenechristmas_gb_base.7z`（德蕾琪娜圣诞） |
| **KB-049** | Fexsc 物理抖动 Mod（`Motion.hlsl`）因 `copy vb0->Region(0, 640)` 物理 CS 被剪枝导致位置流断链；爱芮皮肤黑圈 | Fexsc 物理 CS 改 `StructuredBuffer` 零拷贝接 `Resource_Body_SkinnedOut` 后置挂入 `CommandList_PreSkin_Body`；爱芮 `aria.json` 补齐 `LightMap` DX11 哈希并收录三套皮肤双形态 | 物理范式已沉淀 / 指纹已根治 | `cowdreda_elkini_final_by_fexsc.zip`、`Aria皮肤上有黑圈.zip` |

---

## 案例详情

### KB-001：跨部件借用后置贴图误屏蔽宿主 `SiblingTextures`

- **实机症状**：
  - 薇薇安 `[LL] Vivian` 下半身（腿部/丝袜/鞋子）肤色错误、后发发色异常；上半身衣服与主体几何正常。
- **取证与排查过程**：
  1. 检查转换后的 `port_v2.ini`，发现宿主 `[TextureOverride_Body_BodyA_2Draw]` 与 `BodyB` 仅发射了重定位后 `VivianBodyA` 的贴图，完全丢失了宿主 `VivianHeadA` 的 `SiblingTextures`（`ResourceVivianHeadADiffuse` / `NormalMap` / `LightMap` / `MaterialMap`）。
  2. 追踪 `DrawLoweringPass.cs`，定位到 `CollectBoundPsSlots(effStmts, ...)` 遍历了整个合并后语句块。
- **根本原因**：
  - 在 `CrossPartBorrowPass` 合并跨部件绘制后，语句顺序为：`宿主 drawindexed` → `重定位消费者绑定 ps-t3..t6` → `消费者 drawindexed`。
  - `CollectBoundPsSlots` 没有在**首次绘制（`drawindexed` / `draw` / `drawauto`）处截断**，导致位于首次绘制**之后**的消费者 `ps-t3..t6` 绑定被误计入「宿主已自绑槽位」，进而把宿主原本应在首绘前注入的 `SiblingTextures` 全部抑制。
- **通用修复方案**（Commit `3c6007b`）：
  - 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 中以 `CollectPreFirstDrawBoundPsSlots` 替代全段扫描：仅统计首次绘制指令之前（含被调用的辅助 `CommandList` 内部首个绘制之前）真实绑定的 `ps-t*` 槽位。
  - 在 [`V4Phase3DrawLoweringAndControlFlowTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase3DrawLoweringAndControlFlowTests.cs) 补充跨部件借用合成回归单测。
- **适用边界**：所有同时存在「宿主经典 `this =` `SiblingTextures`」与「跨部件重定位消费者 `ps-t*` 绑定」的 DX11 Mod。

---

### KB-002：旧版 XXMI `LightMap` 与 `MaterialMap` 命名互反（及本地自动学习投毒）

- **实机症状**：
  - 薇薇安修好腿部贴图后，刘海与头顶仍存在明显白灰线条（见实机反馈图），且 `Diffuse` / `NormalMap` 均正常。
  - 在 20-Mod 语料库回归中同时发现柚叶 `yzmodori.zip` 的 Body / Hair / Weapon 三个部位存在完全相同的缺陷。
- **取证与排查过程**：
  1. 导出薇薇安 `VivianHeadALightMap.dds` 与 `VivianHeadAMaterialMap.dds` 做像素与通道统计：
     - `VivianHeadALightMap.dds`：`MeanR = 255.0`, `StdR = 0.09`, `R>=245 占比 = 100%`, `MeanG = 93.1` → **物理上是 `MaterialMap`**（高平直 R + G 通道材质 ID 分段）。
     - `VivianHeadAMaterialMap.dds`：`MeanR = 225.2`, `StdR = 43.0`, `R>=245 占比 = 65.4%`, `MeanG = 14.2` → **物理上是 `LightMap`**（R 通道含 AO 明暗变化 + 低 G）。
  2. 实机手动互换两个贴图绑定后，头顶白线完全消失，光影恢复原生水准。
  3. 同步验证 `yzmodori.zip` 的 8192×8192 BC7 贴图：
     - `YZbodyALightMap.dds`：`R = 255.0 (std = 0.3, >=245: 100%)`, `G = 101.9`（实为 `MaterialMap`）
     - `YZbodyAMaterialMap.dds`：`R = 134.1 (std = 109.2, >=245: 29.2%)`, `G = 4.6`（实为 `LightMap`）
  4. **二次踩坑**：初版纠偏将 `part.KnownDx11TextureHashes` 设为优先级 1，结果被本机 `%LocalAppData%\DX12ModManager\profiles-local\learned-dx11.json` 之前从同一错误 Mod 自动学到的反向哈希（`"ps-t6": ["8e3a20ea"]`、`"ps-t5": ["2af66072"]`）锁死，导致纠偏未生效。
- **根本原因**：
  1. 早期 ZZZ 1.x / 1.7 XXMI 导出脚本或作者手工命名时，将 `LightMap`（`ps-t5`）与 `MaterialMap`（`ps-t6`）的段名及文件名整体互换；在 DX11 下由于旧版 XXMI 按**贴图哈希**替换（`hash = ...` + `this = ...`）而非按槽位名路由，只要哈希与实际贴图对应就能蒙混过关；但在 DX12 必须映射到明确的 `Resource\PB\LightMap` / `Resource\PB\MaterialMap` 语义槽位时，互反命名立刻暴露。
  2. 转换器的自动学习机制在未纠偏前读取了错误命名，反过来污染了本地 `learned-dx11.json` 乃至历史指纹库。
- **通用修复方案**（Commit `94ae793`）：
  1. 新增纯 C# [`DdsChannelSampler.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DdsChannelSampler.cs)：零外部依赖采样 BC7（Modes 0–7 含 Mode 4/5 通道旋转位）、BC1/DXT1、BC3/DXT5、RGBA8 粗块均值 RGB 分布。
  2. 判定不变量 `LooksSwappedLightMapAndMaterialMap(claimedLM, claimedMM)`：
     - `claimedLM.R245Fraction >= 0.90` 且 `claimedLM.MeanR >= 245.0`
     - `claimedLM.R245Fraction >= claimedMM.R245Fraction + 0.15`
     - `claimedLM.MeanG >= claimedMM.MeanG + 20.0`
     - `claimedMM.StdR > claimedLM.StdR`
  3. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs#L2220-L2310) 的 `ResolveAndNormalizeSiblingTextures` 中确立**严格优先级**：
     - **Priority 1**：DDS 物理像素特征检测（互反则自动互换并产出 `V4_SWAPPED_LIGHTMAP_MATERIALMAP_AUTOFIXED` 诊断；若正向物理特征成立则锁定，防止被污染哈希反翻）。
     - **Priority 2**：仅当无法采样双图或特征不显著时，回退至 `KnownDx11TextureHashes`。
     - **回写 IR**：纠偏后同步更新 `draw.SiblingTextures`，确保后续 `Dx11ProfileMatcher.CollectLearnedMappings` 记录的是**正确槽位**，彻底阻断自动学习投毒循环。
- **验证数据**：20-Mod Golden Gate **0 误报**，精准命中薇薇安与柚叶 `yzmodori.zip` 全部互反部位；合成单测覆盖 RGBA8、BC7 Mode 5（含 `rotation = 1`）、污染 `KnownDx11TextureHashes` 覆写与 `CollectLearnedMappings` 正确回写。

---

### KB-003：反虚化贴图槽位偏移静态真值（`$\PB\censor_hint`）

- **实机症状**：
  - 部分带反虚化槽位偏移的部件在 DX12 下贴图槽位整体错位 1 格（`ps-t3..t6` ↔ `ps-t4..t7`），运行时单纯靠启发式判断 `$pb_censor` 偶发误判。
- **根本原因**：
  - 抓帧分析产物中本来就包含每个 Draw 的精确 `ps_srvs` 槽位布局，但此前未持久化到角色指纹 `CharacterPartProfile`，导致编译器只能把判断推迟到运行时。
- **通用修复方案**（Commit `a00dac2`）：
  - 在 `CharacterPartProfile` 增加 `HasCensorSlotOffset` 与 `Dx12SlotLayouts`，`FrameProfileExtractorService` 从抓帧 `ps_srvs` 自动提取槽位真值。
  - 在 `pb_core.ini` 引入 `$\PB\censor_hint` 提示变量，由 `SetTexturesFlushOp.CensorHint` 在发射阶段显式驱动槽位映射，兼顾已知真值与未录入皮肤的平滑降级。

---

### KB-004：3D 绘制残留 `ps-u*` UAV 绑定与非 `t100` 2D 菜单着色器误剪枝

- **实机症状**：
  - 部分带自定义特效/交互 UI 的 DX11 Mod 转换后，3D 角色渲染异常或 2D 切换菜单面板直接消失。
- **根本原因**：
  1. DX11 3D 绘制段中残留的 `ps-u*` UAV 绑定在 DX12 目标管线中不兼容，需在 3D 绘制中剥离。
  2. `UnsupportedEffectPruner` 此前仅放行绑定 `t100` 的 `Draw_2D.hlsl`，导致使用其他贴图槽位（如 `t0`/`t1`）的合法 2D 交互菜单着色器被误判为不支持特效而整段剪除。
- **通用修复方案**（Commit `178215a`）：
  - 3D 绘制统一剥离不兼容的 DX11 `ps-u*` UAV 绑定；放宽 `UnsupportedEffectPruner` 对合法 2D UI `Draw_2D.hlsl` 着色器的槽位白名单，同时保留对真正不兼容自定义 3D PixelShader 的安全剪枝。

---

### KB-005：大世界薄纱黑丝与 CBV-Patch 管线兼容

- **实机症状**：
  - 角色预览界面丝袜透明质感正常，切入大世界后黑丝发黑、失去透肉渐变或参数错乱。
- **根本原因与修复摘要**（Commit `e9b93cf`）：
  - 角色界面与大世界着色器签名与 CBV 参数布局存在差异，叠加部分 Mod 的 `u32 -> blend32` 格式转换与 MatCap 动态路由需求。
  - 详见专项复盘文档：[`DX12_SHEER_STOCKINGS_DEBUG_RETROSPECTIVE.md`](./DX12_SHEER_STOCKINGS_DEBUG_RETROSPECTIVE.md)。

---

### KB-006：IR 降低与发射阶段的状态汇聚缺陷集合

- **典型表现**：
  1. `if / else if` 分支内绑定了 PB 贴图槽位但出分支后未触发 `SetTextures` 刷新。
  2. PureTex 仅做条件守卫（如 `ps == 3` / `ps != 2`）时误发多余 `SetTextures`。
  3. 仅调用辅助函数而未调用 `CommandList\RabbitFX\Run` 的 Mod 被误判为 RabbitFX 管线并注入多余 `RfxDraw`。
  4. 裁剪掉未使用资源后未同步更新 `LiveResourceNames`，导致 `port_v2.ini` 残留死 `[Resource...]` 段。
- **通用修复方案**（Commit `ff6de67`）：
  - `DrawLoweringPass.LowerIfChain` 显式汇聚 `anyBranchStagedPbSlots`；
  - `V4DrawEmitter` 严格校验 `hasPbSlot` 决定是否刷槽；
  - `BodyUsesRabbitFxTransitively` 仅认 `CommandList\RabbitFX\Run`；
  - `PreSkinPlanAssemblyPass` 在计划收尾阶段重建 `LiveResourceNames` 并由 `IrVerificationPass` 守门。

---

### KB-007：多文件 2D UI `CustomShader`（独立 `vs` / `ps`）被单文件覆盖导致分页滑块坐标错位

- **实机症状**：
  - 德蕾琪娜 `sweater_dracaene_fe899` 的 Modding Studio 菜单前两页正常，切换到 **Page 3**（Skin Gloss / Skin Tone 滑块页）后，画面上的滑块轨道位置与鼠标实际点击/拖拽判定区域明显偏移错位。
- **取证与排查过程**：
  1. 核对源 DX11 `Dracaene.ini`，发现 Page 3 调用 `[CustomShaderMSLb18f2c4ce2HUDShapes]`，其声明为 `vs = StudioSliders/menu.hlsl` 与 **`ps = StudioSliders/shape_menu.hlsl`**（两个不同文件）。
  2. 检查转换产物 `port_v2.ini` 与 `shaders\` 目录，发现 `shape_menu.hlsl` 完全未输出，且 `[CustomShaderMSLb18f2c4ce2HUDShapes]` 被错写为 `vs = shaders\pb_ui_1_menu.hlsl` + `ps = shaders\pb_ui_1_menu.hlsl`。
- **根本原因**：
  - `V4AssetPackager.cs` 中 `UiShaderRelPaths` 仅记录每个 UI 段一个路径，解析时写死了 `vsM ?? psM`，忽略了 `ps` 与 `vs` 指向不同 HLSL 文件的场景，导致 `V4DrawEmitter.cs` 把 `vs` 文件同时填给了 `vs` 和 `ps`。
- **通用修复方案**（Commit `29b0e65`）：
  - 将 `UiShaderRelPaths` 改为 `(string VsRel, string PsRel)` 二元组；在 [`V4AssetPackager.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4AssetPackager.cs) 中分别解析与规范化 `vs`、`ps` 阶段着色器（同文件自动复用缓存，异文件分别输出 `pb_ui_1_*.hlsl`、`pb_ui_2_*.hlsl`），并在 [`V4DrawEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs) 独立发射 `vs = ...` 与 `ps = ...`。
- **适用边界**：所有 `vs` 与 `ps` 分属不同 `.hlsl` 文件的 2D UI Overlay `CustomShader`（含 Modding Studio 多页 HUD）。

---

### KB-008：提升至 PreSkin 的 Compute 贴图烘焙捕获 `alias_scope = draw` 资源（`Resource\PB\*`）始终为空

- **实机症状**：
  - 德蕾琪娜 `sweater_dracaene_fe899` 的毛衣颜色、高跟鞋颜色与 Page 3 肤色（Skin Tone）滑块调节完全无效果；查看实机 `d3d12_log.txt` 发现 `CustomShaderMSColor` 与 `ResourceV4TexBakeSrc_*` 零次触发。
- **取证与排查过程**：
  1. 检查 `port_v2.ini`，`CommandListMSColor_*` 在 3D 绘制期执行 `ResourceV4TexBakeSrc_* = ref Resource\PB\Diffuse`，随后 `[CommandList_PreSkin_Body]` 中的 `*_V4Bake` 读取 `@ResourceV4TexBakeSrc_*` 并调用 `copy_desc` + `CustomShaderMSColor`。
  2. 核对 `pb_core.ini` 与 `d3d12.dll` 源码（`DX12CommandListExecutor.h:6670`、`DX12CommandListExecutor.cpp:3861`）：
     - `Resource\PB\Diffuse` 声明了 **`alias_scope = draw`**，赋值只写入执行器局部表 `mLocalResourceAliases`，从不写入全局 `gResourceAliases`；
     - 而目标 `ResourceV4TexBakeSrc_*` 是全局资源（非 `alias_scope = draw`），其 `= ref Resource\PB\Diffuse` 落入静态函数 `DX12CommandListExecutor::AssignNamedReference`，仅查全局 `gResourceAliases.Resolve(...)`，结果永远解析为空！
- **根本原因**：
  - `OffscreenBakeBuilder` 将 3D 绘制期 Compute 贴图烘焙提升到 PreSkin 时，直接把 `Resource\ZZMI\Diffuse` 下沉为 `Resource\PB\Diffuse` 作为全局捕获源，撞上了 DX12 `alias_scope = draw` 的局部作用域隔离。
  - （注：同包内 `CustomShaderMSSkinGloss` 属于耦合 DX11 引擎 3D 光照寄存器的附加 PixelShader，已被 `UnsupportedEffectPruner` 按预期安全剥离为 `PrunedGameCbCoupled`，与本条调色 Compute 烘焙无关。）
- **通用修复方案**（Commit `29b0e65` + `827dcee`）：
  1. **打破 `alias_scope = draw` 隔离**：在 [`OffscreenBakeBuilder.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/OffscreenBakeBuilder.cs) 检测到被提升的 Compute 贴图烘焙源为 `Resource\ZZMI\*` / `Resource\PB\*` 时，自动分配非 draw-local 的全局影子资源 `ResourceV4PbBakeShadow_<Slot>`，在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 中同步镜像赋值（烘焙桩除外），让 3D 绘制期捕获到真实的源贴图视图。
  2. **升级 `copy_desc` UAV 目标为持久化 `RWTexture2D`（解决「拉动滑块整人变黑」）**：
     - 实机复测发现打破 `alias_scope = draw` 后，`copy_desc` 已能分配输出贴图并绑定到漫反射槽位，但角色拉动滑块瞬间变成纯黑 `(0,0,0,0)`；核对 `d3d12.dll` `DX12CustomCompute::ResolveTexture`（`DX12CustomCompute.cpp:1380/1431`）证实：DX12 计算管线的 UAV 写入**仅支持带静态 `width`/`height` 的持久化 `RWTexture2D`（`IsPersistentRwTextureConfig`）**，不支持向 `copy_desc` 捕获纹理或 2 跳别名（`ResourceMSColorTarget`）写入 UAV，导致调色 CS 被 `binding_unavailable` 拒跑、残留全黑零初始化缓冲。
     - 现由 `OffscreenBakeBuilder.TryResolveBakeSourceDimensions` 从 VFS 中静态解析各调色调用点真实源贴图（`.dds`/`.png`）的精确 `(width, height)`（如主体 `4096×2048`、面部 `2048×2048`），通过 `meg.ReplaceSectionStatements` 将输出贴图升级为持久化 `type = RWTexture2D`，去掉 `copy_desc` 与 `if @Out != 0`，并在 `*_V4Bake` 中直接绑定 `cs-u* = <OutTex>` 与 `cs-t* = ref ResourceV4TexBakeSrc_*`（同时剥离 `[CustomShader*]` 内冗余的别名槽赋值）。
- **适用边界**：所有依赖 `Resource\ZZMI\*` / `Resource\PB\*` 或 Mod 自带 `.dds`/`.png` 源贴图、并被 V4 提升至 PreSkin 执行的 Compute 贴图烘焙 / 实时调色 / 肤色 Shader（零改动 `d3d12.dll`）。

---

### KB-009：高槽位 MatCap 备份/还原被剥离导致丝袜 MatCap 泄漏至后续鞋子等子绘制

- **实机症状**：
  - 挽昼·艾尔妲 `eldreda-sunbringer-night-vine-full-ver-4-2-v4` 鞋子在原本应为纯黑（`d051.dds`）的情况下，在大世界与角色界面发灰、在战斗里发棕。
- **取证与排查过程**：
  1. 解析网格与贴图：`CL041`（鞋子，在 `Body` 主绘制内位于丝袜 `CommandList225C` 之后绘制）使用 `d051.dds` + `d053.dds`（`MatRow = 3`）+ `d052.dds`（`MaterialMap.b = 253/255`，满权重采样 MatCap）。
  2. 对比源 DX11 `a.ini` 与转换后的 `port_v2.ini`：
     - 源 `a.ini` 的 `[CommandList225C]` 对高槽位 MatCap 执行了完整的备份与还原：`Resource228S = ref ps-t38` → `ps-t38 = ref Resource026` → 绘丝袜 → `ps-t38 = ref Resource228S` → `Resource228S = null`。
     - 转换前 `UnsupportedEffectPruner` 把 `ps-t38` 映射成了原生 `ps-t7/ps-t8`，却把 `Resource228S` 当成普通高槽位备份直接剥离，同时 `DrawLoweringPass` 把直接 `ps-t7/ps-t8` 绑定绕进了 `Resource\PB\GlowMap` 并注入了多余 `run = CommandList\PB\SetTextures`。
  3. 结果丝袜绘制结束后，`ps-t7` 上仍残留丝袜专用 MatCap 数组 `Resource026`（`d062.dds`），后续绘制的鞋子（`MatRow = 3`）被迫采样了错误的 MatCap 层，随场景光照呈现灰/棕色。
- **根本原因**：
  - `UnsupportedEffectPruner.CollectHighSlotBackupResourceAliases` 将被映射到原生槽位的 MatCap 高槽位备份别名与待剥离高槽位备份混为一谈，导致缺少绘制后还原；`DrawLoweringPass.EmitDirectPsSlotBinding` 又未区分 `MatCapArrayResourceNames` 的直绑语义。
- **通用修复方案**（Commit `f7fdd02`）：
  1. 在 [`UnsupportedEffectPruner.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/UnsupportedEffectPruner.cs) 中拆分 `matCapBackupAliases`，对 `MatCapArrayOverride` 映射的高槽位自动降低为原生 `ps-t8`/`ps-t7`（带 `ps != 2 && ps != 4` 及 `->array > 1` 守卫）的完整保存、绑定、还原与置空链路，并保留备份 `[Resource*]` 声明。
  2. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 的 `DrawLoweringContext` 引入 `MatCapArrayResourceNames`，直接发射 `AssignOp` 绑定 `ps-t7`/`ps-t8`，不再经过 `Resource\PB\GlowMap` 或污染 `SetTextures`。
  3. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增合成回归单测 `V4Converter_PreservesMatCapHighSlotSaveRestore_AndPreventsLeakToSubsequentSubDraws`。
- **适用边界**：所有通过高槽位 `Texture2DArray` 替换局部部件 MatCap、并在同一 `TextureOverride` 内继续绘制其他子网格的 DX11 Mod。

---

### KB-010：大世界丝袜不透肉（DX11 `ShaderRegex` 强切 MatCap Slice 未同步进 `CbvPatchCompute`）

- **实机症状**：
  - 艾尔妲 `eldreda-sunbringer-night-vine-full-ver-4-2-v4` 在角色界面与战斗中丝袜透肉质感正确，但切入大世界后丝袜变成不透肉的光滑暗灰/厚黑色，且实机管道确认 `CustomShader2253`（`dispatch(3,1,1)`）已正常执行。
- **取证与排查过程**：
  1. 通过命名管道 `TRACE_ARM` + `SHADER_BYTES` + `dxc.exe -dumpbin` 实机反汇编大世界主体着色器 `1fac259c32de9969` 与角色界面着色器 `36b2c3c37e57ca47`，确认两者均以 `cb[row + 10].x < 50.0` 门控 MatCap 并用 `cb[11].x` 作为 `t7`（`Texture2DArray`）采样层索引。
  2. 拆解 `Resource026`（`d062.dds`，`R16G16B16A16_FLOAT` 14 层 `2darray`）：**唯有 slice 7** 为透肤暖肉色且 `alpha = 2.0`（`(0.583, 0.477, 0.459, 1.998)`），其余 13 层全为冷灰/中性灰且 `alpha = 1.0`。
  3. 回看源 DX11 `a.ini` 的 `[ShaderRegex009]` 与 `s014.hlsl`：
     - `s014.hlsl`（`CustomShader2250..2253`）只改写了 `NV_DIFFUSE`、`NV_SHADOW`、`NV_WIDTH`，并注明 `// Preserve native reflection indices.`——故意不改 `originalRows[11].x`；
     - DX11 依靠 `[ShaderRegex009]` 在像素着色器中强行把 `row == 1` 的 `< 50.0` 判断置真并强制 `mov silk.z, l(7.0)` 采样 slice 7。
  4. DX12 剥离 DXBC `ShaderRegex009` 后，大世界原版 `cb4[11].x` 并非 `7.0`（或 `>= 50.0`），导致大世界丝袜采样了灰冷层或跳过 MatCap。
- **根本原因**：
  - V4 编译器在将 `MatCapArrayOverride` 类 `ShaderRegex` 降低为原生 `ps-t7/ps-t8` 替换时，只移植了贴图槽位替换，遗漏了该 `ShaderRegex` 对目标材质行（`row`）强制指定 `MatCap` slice 与绕过 `< 50.0` 门控的语义。
- **通用修复方案**（Commit `f7fdd02`）：
  1. 在 [`ShaderRegexIntentMatcher.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Contracts/ShaderRegexIntentMatcher.cs) 中为 `MatCapArrayOverride` 通用提取 `MatCapOverrideCbvRow`（从 `.Pattern` 的 `cb[34][row + base].x` 与 `.Replace` 的 `ieq ..., ${row}, l(rowIdx)` 计算 `base + rowIdx`）及 `MatCapOverrideSlice`（从 `mov *.z, l(slice)` 提取）。
  2. 在 [`ModExecutionGraph.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/ModExecutionGraph.cs) 为 `TryPrecompileShaderToSm6Cso` 扩展可选的源码变换委托（同时覆盖主文件与 `#include` 头文件）。
  3. 在 [`OffscreenBakeBuilder.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/OffscreenBakeBuilder.cs) 预编译 `CbvPatchCompute` 时，自动在原有调色板守卫 `if (...) { ... }` 块内注入 `if (index == <row>) row.x = asuint(<slice>);`（实机验证 `v4_cs_CustomShader2253.cso` 已包含 `index == 11 -> 0x40E00000 (7.0f)`）。
  4. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增合成回归单测 `V4Converter_InjectsMatCapSliceOverride_FromShaderRegexIntoCbvPatchCompute`。
- **适用边界**：所有组合使用 `MatCapArrayOverride` `ShaderRegex`（强指定 `row` 与 slice）+ `CbvPatchCompute`（`RWBuffer<uint4>` 材质 CBV 拷贝改写）的丝袜/布料/反光材质 Mod。

---

### KB-011：角色界面单面斗篷/裙摆正面内侧露出原版贴图（`pb_core.ini` `if ps == 2` 漏绑 Diffuse/LightMap）

- **实机症状**：
  - 艾尔妲 `eldreda-sunbringer-night-vine-full-ver-4-2-v4` 在**大世界**与**战斗**中斗篷内外均为正常的黑底花纹；但在**角色界面**中，从背面看黑色皮革斗篷正常，从正面看腿后的斗篷内侧却变成原版艾尔妲的亮蓝+猩红贴图（背面右侧蝠翼边缘也泛红）。
- **取证与排查过程**：
  1. 在角色界面实机执行 `TRACE_ARM op=draw_indexed`，确认斗篷（`cd8acd51`，`19665` 索引）全场仅有 2 次绘制：主色 `36b2c3c37e57ca47`（`ev=9`）与描边 `6ca74992200d35ca`（`ev=20`，所有角色指纹均标为 `ShaderOverride_PS_CharOutline`，`filter_index = 2`），不存在任何未跳过的原版斗篷网格。
  2. 反汇编 `6ca74992200d35ca`（`outlineFragment`）证实：该 Pass 不仅用 `CULL_FRONT` 绘制反面，且在像素着色器中直接采样 **`t2`（Diffuse）** 与 **`t3`（LightMap）** 参与最终着色。
  3. 对比大世界/战斗描边 Pass（`1535d3f1a8b3e11f`，未被标为 `ps == 2`）与角色界面描边 Pass（`ps == 2`）在 `pb_core.ini` 中命中的分支：
     - 大世界/战斗命中 `elif ps-t4->format == 53 || 54 || 56`，正确替换了 `ps-t2 = ref Resource\PB\Diffuse` 与 `ps-t3 = ref Resource\PB\LightMap`；
     - 角色界面命中 `if ps == 2`，该分支**仅写了 `$pb_is_outline_pass = 1`**，漏掉了 `ps-t2`/`ps-t3` 绑定！
- **根本原因**：
  - 绝区零的反转法线描边 Pass（`CULL_FRONT`）对封闭实体仅露出 1 像素轮廓，但对**单面片网格（斗篷/飘带/裙摆）**在正面视角下会直接渲染整块朝向镜头的内表面；`pb_core.ini` 的 `if ps == 2` 分支遗漏了 `Diffuse`（`ps-t2`）与 `LightMap`（`ps-t3`）替换，导致所有使用单面片斗篷/裙摆的角色 Mod 在角色界面内侧均暴露原版贴图。
- **通用修复方案**（Commit `f7fdd02`）：
  1. 在 [`Dx12ModService.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Dx12ModService.cs#L679-L690) 生成的共享 `pb_core.ini` 中，为 `if ps == 2` 分支补齐带深度格式守卫（`format != 53 && format != 54 && format != 56`）的 `ps-t2 = ref Resource\PB\Diffuse unless_null` 与 `ps-t3 = ref Resource\PB\LightMap unless_null`。
  2. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增回归单测 `SharedCoreIni_CharOutlineBranchPs2_BindsDiffuseAndLightMapForSingleSidedBackfaces`。
- **适用边界**：全角色通用修复（更新 `pb_core.ini` 即对所有角色 Mod 生效，无需重转历史 Mod；覆盖所有 `filter_index = 2` 角色描边 Pass）。

---

### KB-012：瞬态状态标志（如 `$ult_active`）被全局广播，导致热键锁死与战斗变身无法回退

- **实机症状**：
  - 叶瞬光 `ye_shunguang_crimson_moon_white_plume_base_ver_34` 按 `↓` 切换黑白衣形态无响应、白形态专属键 `i`（发尾色）无法触发；战斗开大后自动切为白发白衣形态，但大招结束后不会自动切回黑衣常态。
- **取证与排查过程**：
  1. 核对源 DX11 `Ye Shunguang.ini`：大招检测段 `[TextureOverride_Ultimate_Start]`（`dd46b065`，对应 DX12 `WhiteBackRing` `b134e131`）在大招期间写入 `$ult_active = 1` 与 `$swapkey1 = 1`；`[Present]` 通过 `post $prev_ult_state = $ult_active`、`post $ult_active = 0` 和 `if $prev_ult_state == 1 && $ult_active == 0` 在大招结束瞬间还原 `$swapkey1 = $pre_ult_swapkey1`；`[KeySwap_1_0]`（`↓`）条件为 `$active1 == 1 && $ult_active == 0 && $lock_active == 0`。
  2. 检查转换产物 `port_v2.ini`，发现 `$ns_ini2_Ye_Shunguang_ult_active = 1` 被错误注入到了 `Body`、`Part3`、`Part5`、`Part8`、`Part9`、`Part13`、`Hair` 等全部绘制段中。
- **根本原因**：
  - `ActiveSetRegex` 会收集所有命名含 `active` 且在 `TextureOverride` 中赋正值的变量（`allActiveFlags`），旧版仅剔除在 `ibDraws` 条件分支里被测试的变量，遗漏了三类瞬态/状态机标志：
    1. 在 `[Key*]` 或 `[Present]` 中做 `== 0` / `<= 0` / `!= 1` 判否的阻塞型标志；
    2. 在 `[Present]` 赋值右值（RHS）被读取做边沿检测的标志（如 `post $prev_ult_state = $ult_active`）；
    3. 仅由附带非 active 状态赋值（如 `$swapkey1 = 1`）的 `FlagOnly` 触发段写入的标志。
  - 一旦被全局广播，该标志每帧恒为 `1`，直接锁死 `== 0` 条件的热键并使 `[Present]` 下降沿回退永不触发。同时 `PresentAndControlFlowPass.ReplaceDeadActiveNodes` 也需避免把 `== 0` / `<= 0` 判否误替换为在场门控 `$active > 0`。
- **通用修复方案**（Commit `0a4d5ac`）：
  1. 在 [`Dx11ModFrontend.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ModFrontend.cs) 抽取通用过滤函数 `FilterHoistableActiveFlags`（同时由 [`V4SemanticAnalyzer.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4SemanticAnalyzer.cs) 与 `Dx11ModFrontend` 调用），按上述 4 条纯语义规则剔除瞬态标志，仅保留真正的角色在场标志全局广播。
  2. 在 [`PresentAndControlFlowPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PresentAndControlFlowPass.cs) 保护 `ReplaceDeadActiveNodes` 不重写 `== 0` / `<= 0` 判否表达式。
  3. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增合成回归单测 `V4Converter_DoesNotHoistTransientUltActiveFlag_FromFlagOnlyTriggerIntoBodyDraws`。
- **适用边界**：所有通过大招/技能/特定特效部件 `FlagOnly` 触发器驱动自动形态切换、热键互斥或 `[Present]` 边沿状态机的 DX11 Mod。

---

### KB-013：`CommandListSkinTexture` 连续 IB 触发组未关联共享 `this =` 纯贴图段，导致换脸失效与多段头发错色

- **实机症状**：
  - 叶瞬光 `ye_shunguang_crimson_moon_white_plume_base_ver_34` 按 `0`（Face 换脸）无任何变化；切换到白发/白衣形态时，中间刘海与后发变白，但两侧狐耳鬓角刘海仍保持原版深棕色，出现明显发色分层。
- **取证与排查过程**：
  1. 检查源 DX11 `face.ini`：`[TextureOverrideFaceIB]`（`hash = c28e6303`，即叶瞬光 `Face` `471ce033`）仅含 `run = CommandListSkinTexture`，紧随其后的 `[TextureOverrideEllen.HeadA.Diffuse.1024]`（`hash = 6ed0c951`）用 `this = Resource_Face1 / Resource_Face2` 切换面妆；因作者复制粘贴了艾莲段名且 `6ed0c951` 未收录在 `Face.knownDx11TextureHashes`，转换器整段丢弃了 `Face`。
  2. 检查源 DX11 `Ye Shunguang.ini`：连续三个无几何 IB 触发段 `[TextureOverridehairIB]`（`01ef4403` = `Part4`）、`[TextureOverridehairIB2]`（`999bff94` = `Hair`）、`[TextureOverridehairIB3]`（`38b3bd13` = `Part7`）均只写 `run = CommandListSkinTexture`，随后共享同一个 `[TextureOverridehair]`（`hash = 79f6acd7`，`this = Resource_hair1 / Resource_hair2`）；旧版转换器丢弃了三个 IB 触发段，仅靠段名 `hair` 语义兜底命中了 1 个部位 `Hair`（`3791bbf0`），漏掉了 `Part4`（`41759657`）与 `Part7`（`372b9800`）。
- **根本原因**：
  - 经典 XXMI 纯贴图替换常用「一个或多个仅含 `run = CommandListSkinTexture` 的 IB 触发段 + 紧邻的 `this = Resource_*` 贴图哈希段」组合声明目标部件；旧版前端在分类 `TextureOverride` 时直接丢弃了无 `ib`/`vb`/`skip`/`flag` 的 `CommandListSkinTexture` 触发段，导致贴图段丢失精确的 IB 归属列表。
- **通用修复方案**（Commit `0a4d5ac`）：
  1. 在 [`Dx11ConverterIr.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ConverterIr.cs) 为 `PureTexOverrideInfo` 增加 `AssociatedSkinTextureIbHashes`。
  2. 在 [`V4SemanticAnalyzer.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4SemanticAnalyzer.cs) 与 [`Dx11ModFrontend.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ModFrontend.cs) 中，按单 INI 文档顺序追踪连续 `CommandListSkinTexture` IB 触发组并绑定到紧随其后的 `this =` 纯贴图段（剔除已有 3D `IbDraw` 的哈希）。
  3. 在 [`Dx11ProfileMatcher.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ProfileMatcher.cs) 中优先通过 `AssociatedSkinTextureIbHashes` 匹配**全部**未做 3D 网格替换的目标部位并分发该纯贴图段（同时保留不交集精确贴图哈希的优先级，防止误串其他部位）。
  4. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增合成回归单测 `V4Converter_AssociatesContiguousCommandListSkinTextureIbGroup_WithSharedThisPureTexAcrossAllPartsAndUnrelatedNames`。
- **适用边界**：所有采用 XXMI `CommandListSkinTexture` 触发组 + 共享/异名 `this =` 纯贴图覆写的面妆、多段头发、配饰换色 Mod。

---

### KB-014：作者漏放可选 UI 贴图文件导致未定义资源校验阻断（及 DXC 并发加载竞态）

- **实机症状**：
  - 林德薇恩 `林德维恩婚纱.zip` 在 V4 转换自检时直接报错阻断：`段 [CommandList_..._DrawUIHeader] 引用了未定义的资源 [Resource_..._UIHeader]` / `UIFooter`。
- **取证与排查过程**：
  1. 解包检查 `UIBlock.ini`，确认 `[ResourceUIHeader]`（`filename = res/Header.png`）与 `[ResourceUIFooter]`（`filename = res/Footer.png`）已声明，但源压缩包的 `res/` 目录根本没有这两个 PNG 文件。
  2. 对照 `V4AssetPackager.cs` 与 `DrawLoweringPass.cs`：`V4AssetPackager` 按预期跳过了 `ResolvedVfsPath` 为空的缺失文件资源，但 `DrawLoweringPass.BuildKnownResourceNames` 仍把全部 `Graph.Resources.Keys` 当作有效资源，导致 `EmitDirectPsSlotBinding` 仍原样发射了 `ps-t100 = Resource_..._UIHeader`。
- **根本原因**：
  - 在 DX11 3DMigoto 中，缺失文件的 `[Resource*]` 退化为空资源（`null`），不影响整包加载；V4 降低层与打包层对「缺失文件资源」的有效性口径不一致，制造了悬空引用。
  - 同期排查全量并发单测时还发现 `DxcCompilerInterop.EnsureLoaded()` 的双检锁竞态：`_loadAttempted = true` 在 `_createInstance` 赋值前即置位且未标 `volatile`，并行线程可能瞬时误判 `dxcompiler.dll` 缺失。
- **通用修复方案**（Commit `4268604`）：
  1. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 中使 `BuildKnownResourceNames` 剔除 `filename` 存在但 `ResolvedVfsPath` 为空的缺失文件资源；在 `EmitDirectPsSlotBinding` 中，对 `slotNum >= 50`（2D UI 槽位）缺失资源安全降级输出 `ps-tN = null`，对 `< 50` 的 3D 槽位安全跳过不覆盖原版贴图。
  2. 在 [`DxcCompilerInterop.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Reflection/DxcCompilerInterop.cs) 将 `_loadAttempted` 改为 `volatile` 并移至 `_createInstance` 赋值之后。
  3. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增回归单测 `V4Converter_BindsNullForMissingFileUiTextureResource_InsteadOfFailingUndefinedResourceValidation`。
- **适用边界**：所有作者遗漏部分可选 UI 装饰图或孤立纹理文件的 DX11 Mod。

---

### KB-015：跨部件 `so0` 合并消费者缺少主贴图继承及 `ps-t5`/`ps-t6` 通道纠偏遗漏

- **实机症状**：
  - 浮波柚叶 `yzmodori.zip` 头发、面妆、雨伞、比基尼上衣贴图均正常，但腿部、手臂与借用自 `Body` 的躯干下半截全错显为原版水手服黑丝/袖子贴图；且 `Accessory`（狸猫阿釜）出现 11 骨旧骨架碰撞预警。
- **取证与排查过程**：
  1. 检查 `YZMod/YZ.ini`：`[TextureOverrideYZlegA]` 借用了 `Body` 的 `ResourceBodyVB0 = ref so0` 合并绘制，但没有写 `TextureOverrideYZlegADiffuse`，在 DX11 下依靠与 `Body` 共享 `be85f061` 等贴图哈希生效。
  2. 检查 `profiles/yuzuha-ukinami.json`：`Legs.knownDx11TextureHashes` 为 `null`，且 `Accessory`（狸猫阿釜 `e72984d1`，88 骨 4662 顶点）混入了背包/背带的 `cf3172e4`（11 骨 676 顶点）与 `81bca595`（51 骨 4267 顶点）。
  3. 进一步核查 `port_v2.ini` 发现：补齐 `Legs` 贴图哈希后，`Body` 自动触发了 `LightMap`/`MaterialMap` 互换纠偏，但 `Legs` 仍保持反相——根因是 `allClassicTexByHash` 写入的 `SlotKind` 为 `"ps-t5"`/`"ps-t6"`，而 `ResolveAndNormalizeSiblingTextures` 仅识别字面 `"LightMap"`/`"MaterialMap"`。
- **通用修复方案**（Commit `fc7685e`）：
  1. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 新增跨部件 `so0` 生产者贴图继承：当合并消费者缺少自身 `ps-t3`（Diffuse）或 `ps-t4`（NormalMap）时，自动按 `So0StaticPlan.AliasSteps` / `Vb0AliasProducerPreSkinKeys` 溯源至同 INI 的 `so0` 生产者并继承纠偏后的 `SiblingTextures` 与 `NormalMap`（无需依赖指纹库预填消费者 `KnownDx11TextureHashes`）。
  2. 在 `ResolveAndNormalizeSiblingTextures` 中按 `Dx11IniSyntax.ResolveTextureSlot` 同步识别 `"ps-t5"`/`"ps-t6"`，使 `allClassicTexByHash` 分发的贴图对同样受 DDS 通道物理证据纠偏保护。
  3. 在 [`yuzuha-ukinami.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/yuzuha-ukinami.json) 补齐 `Legs` 共享贴图哈希并清理 `Accessory` 误收录的背包哈希；在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增无贴图哈希指纹下的合成回归单测 `V4Converter_InheritsSo0ProducerSiblingTextures_WhenMergedConsumerLacksDiffuseEvenWithoutProfileTextureHashes`。
- **适用边界**：所有采用经典 XXMI `this =` + 跨部件 `so0` 合并（如 `Legs` 借用 `Body`）且共用同一贴图图集的角色 Mod。

---

### KB-016：`LowerIfChain` 中和外部库条件变量后沿用过期 `ConditionAst`

- **实机症状**：
  - 蕾米埃尔 `remielle_og_variant_seraphic_sin_v02_nsfw.rar` 在 V4 转换校验阶段直接失败：`引用了未定义的外部命名空间变量 $\RabbitFX\RabbitFXFilter`。
- **取证与排查过程**：
  1. 检查源 INI：存在 `if ps != $\RabbitFX\RabbitFXFilter`（用于判断当前绘制是否为 RabbitFX 描边/特效着色器）。
  2. 追踪 `DrawLoweringPass.LowerIfChain`：`NeutralizeStrippedExternalVarsInExpression` 已经正确把条件文本改写为 `ps != 2`，但紧接着构建 `LoweredIfBranch` 时仍把原始未修改的 `branch.ConditionAst` 传给表达式重写器，导致打印阶段把原始 `$\RabbitFX\RabbitFXFilter` 又写回了 `port_v2.ini`。
- **根本原因**：
  - `IniIfBranch` 同时携带 `ConditionRaw` 文本与预解析 `ConditionAst`；当 `NeutralizeStrippedExternalVarsInExpression` 改写了 `ConditionRaw` 却未同步重解析 `ConditionAst` 时，AST 优先于文本生效，令外部变量中和形同虚设。
- **通用修复方案**（Commit `aa61301`）：
  1. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 的 `LowerIfChain` 中，凡 `NeutralizeStrippedExternalVarsInExpression` 改写了条件文本，即用 `IniExprParser.TryParse` 同步重解析 `ConditionAst`。
  2. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 补充回归单测验证中和后的条件零残留外部变量。
- **适用边界**：所有在 `if`/`elif` 条件中引用已剥离外部库变量（如 `$\RabbitFX\RabbitFXFilter`、`$\ORFix\*` 等）的 DX11 Mod。

---

### KB-017：`VbStream` 重复静态工作缓冲声明 + `= copy` 破坏 `RWBuffer` UAV 可写标记

- **实机症状**：
  - 林德薇恩 `lindverneskintoggle_og_foresta_cf170.zip`（晴夜闲游）可按 `/` 正常呼出 2D 交互菜单、点击开关与拖动滑块均能写入 `d3dx_user.ini`，但角色模型完全没有任何变化（所有开关和滑块均无反应）。
- **取证与排查过程**：
  1. 实机检查 `d3d12_log.txt`：每帧连续刷屏 `func=DX12CustomCompute,status=binding_unavailable,section=CustomShader\...\qf0921a7714ba,kind=1,slot=5`（`q20958dfef864` / `qa4da66cbfeab` / `q236e853d6bb2` / `qb25246b5e421` / `qa7952322e482` 共 6 个形态/滑块 CS 全部 `kind=1` UAV 绑定失败）。
  2. 实机运行 `pb_pipe_diag.py active-resources` 与 `SKIN_PROBE`：确认 `TextureOverride_PreSkin_Body` 每帧都在触发，但因内部 CS 失败导致 `Resource_Body_SkinnedOut` 未发布，角色 `vb0` 保持原版 30,921 顶点（`vb0PreSkinProducerTag == 0`），`BodyA`/`BodyB` 全部因 PreSkin 身份校验不匹配而未接管（`evictable_tex_cnt = 0`），整个人退回纯原版模型。
  3. 排查 `port_v2.ini` 与运行时 `DX12CustomCompute.cpp` 发现双重根因：
     - **根因 1（重复段覆盖）**：`V4AssetPackager` 未将 `PreSkin` / `VbStream` 的 `EmittedWorkBufferSections` 加入 `alreadyEmittedRes`，导致 8 个 `RWBuffer` 工作缓冲在文件末尾又被 `LiveResources` 以原始 DX11 `filename = PortMeshes\*.buf` 静态缓冲重复输出了一遍，把可写 `RWBuffer` 盖成只读静态上传缓冲。
     - **根因 2（`= copy` 丢 UAV 标志）**：去重后 `binding_unavailable` 仍存在。追踪 `DX12CustomCompute.cpp` `RecordBufferSnapshot(..., copyDesc = false)`（line 3130）与 `ResolveBuffer`（line 1219）发现：`ResourceWork = copy ResourceV4_*_Vb0Cur` 走 `copyDesc = false`，分配的会话快照**不带 `D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS`**（`writableRegionRef = false`）；随后 `CustomShader` 绑定 `cs-u5 = ResourceWork` 时，`ResolveBuffer` 优先命中 `session.snapshots` 中的只读快照并直接拒绝 UAV 写入。
- **根本原因**：
  - V4 打包阶段遗漏排除 `PreSkin` 阶段已发射的合成/工作缓冲；且在 DX12 运行时下，对 `RWBuffer<uint>` 工作缓冲直接写 `ResourceWork = copy <src>` 会创建不可写的会话拷贝快照，破坏后续就地变形 CS 的 UAV 绑定。
- **通用修复方案**：
  1. 在 [`V4AssetPackager.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4AssetPackager.cs) 中将所有 `PreSkinPlans`（含 `SkinnedOut`/`LivePalette`/`PreSkinMorph`/`PostSkinMorph`/`BoneRewrite`/`VbStream.EmittedWorkBufferSections`）、`MultiPartSkeletonPlans`、`ComputeBakePlans` 已发射资源全部预填进 `alreadyEmittedRes`，彻底杜绝重复 `[Resource*]` 段。
  2. 新增通用零售签名 SM6 计算着色器 [`generic_copy_u32_dx12.hlsl`](file:///d:/ProjectBunny-Test/ModManager/bundled-skills/port-dx12-mods/shaders/generic_copy_u32_dx12.hlsl)（`Buffer<uint> t0 -> RWBuffer<uint> u0`, `numthreads(256, 1, 1)`）及 `.cso`；在 [`PreSkinChainBuilder.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinChainBuilder.cs) 与 [`PreSkinPlanAssemblyPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinPlanAssemblyPass.cs) 中将 `VbStream` 工作缓冲的 `ResourceWork = copy <src>` 自动降级为 `CustomShader_V4_CopyU32_*` 原生计算拷贝（并将使用 `copy vb0/vb2` 的单着色器变形链统一移交 `HoistVbStreamPreSkinChains` 处理）。
  3. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增纯合成回归测试 `V4Converter_DoesNotDuplicateFileBackedWorkBuffers_WhenVbStreamPreSkinEmitsRwBuffer`。
- **适用边界**：所有通过 `ResourceWork = copy vb0/vb2` + 就地 `RWBuffer<uint>` 计算着色器实现体型滑块、LVD 服装变形或权重补丁的 DX11 Mod。

---

### KB-018：IA 槽位临时保存/恢复（`ResourceSave = ref ib/vb1`）在 DX12 Mod 缓冲上失效致身体与鞋子消失

- **实机症状**：
  - 修好 KB-017 后，林德薇恩 `lindverneskintoggle_og_foresta_cf170.zip` 的衣服、裙子、头饰、手部正常渲染且 UI 可调，但整个躯干皮肤、双腿与鞋子完全消失（只剩悬空衣服）。
- **取证与排查过程**：
  1. 对照源 DX11 INI 与 `port_v2.ini`：
     - `BodyA` 内部有临时切小纹理缓冲的括号：`Resourceqcd16a69c17ca = ref vb1` → `vb1 = Resourceq039b9193825e`（仅 30,921 顶点）→ `vb1 = ref Resourceqcd16a69c17ca`；`DrawLoweringPass.cs` 仅放行 `Vb1RenameMap` 内的资源，直接删掉了恢复语句 `vb1 = ref Resourceqcd16a69c17ca`，导致后续 `CommandListq1ac9808228ec` 永远卡在 30,921 顶点的小 `vb1` 上。
     - `CommandListq1ac9808228ec`（及 `BodyB`）内部有临时切小 IB 的括号：`Resourceqc132f0b5166a = ref ib` → `ib = Resourceq918334bd09fe`（仅 1,572 索引）→ `ib = ref Resourceqc132f0b5166a` → 紧接着绘制身体（`drawindexed = 90198, 48561, 563`）和鞋子（`drawindexed = 13632, 21048, 202`）。
  2. 核查运行时 `DX12CommandListExecutor.h`（line 6805）与 `DX12CustomCompute.cpp` `CopyIaBuffer`（line 5431）：`ResourceSave = ref ib` 调用 `DX12CopyCustomComputeIndexBuffer(..., boundAllocation = nullptr)`，因当前绑定的是 Mod 自建上传缓冲（不在游戏 `DX12ResolveBufferResourceByGpuVa` 追踪表中），拷贝直接返回 `false` 并把 `ResourceSave` 清空为 `null`；随后 `ib = ResourceSave` 无法恢复主 IB，使 `ib` 卡死在 1,572 索引的小 IB 上，后续索引偏移 `48561`（身体）与 `21048`（鞋子）全部越界退化消失。
- **根本原因**：
  - 在 DX12 运行时下，对已绑定为 Mod 资源的 `ib`/`vb1` 执行硬件侧 `ResourceSave = ref ib/vb1` 无法通过游戏 GPU VA 表反查到 Mod 资源对象；而 `DrawLoweringPass` 在 `Draw3D` 中也未保留 `vb1` 还原语句。
- **通用修复方案**：
  1. 在 [`V4CompiledPlan.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4CompiledPlan.cs)、[`IrVerificationPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/IrVerificationPass.cs) 与 [`PreSkinPlanAssemblyPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinPlanAssemblyPass.cs) 引入按需发射的 Mod 侧 IA 别名追踪器 `[Resource_V4_CurIb]` 与 `[Resource_V4_CurVb1]`。
  2. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 中用深度栈追踪 `ResourceSave = ref ib/vb1` … `ib/vb1 = ref ResourceSave` … `ResourceSave = null` 括号：剥离失效的硬件侧 `ref ib/vb1` 快照，将恢复指令统一降级为 `ib = ref Resource_V4_CurIb` / `vb1 = ref Resource_V4_CurVb1`，并仅对括号外（depth 0）的 `ib`/`vb1` 绑定标记 `TrackAsCurrent = true`（确保 `gResourceAliases` 惰性解析不被括号内临时绑定污染）。
  3. 在 [`V4DrawEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs) 中，仅当 Mod 实际使用该追踪器时自动在 `TexcoordBlock` / 前置 `ib` / depth-0 `ResourceBindOp` 后同步发射 `Resource_V4_CurIb = ref ...` 与 `Resource_V4_CurVb1 = ref ...`。
  4. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增纯合成回归单测 `V4Converter_LowersIaSlotSaveRestoreBrackets_ToModSideAliasTrackers`。
- **适用边界**：所有在 `TextureOverride` 或 3D 辅助 `CommandList` 内使用 `ResourceSave = ref ib` / `ResourceSave = ref vb1` 临时切换子网格索引缓冲或 UV 缓冲并恢复的 DX11 Mod。

---

### KB-019：纯贴图覆写段残留已删除的悬空 `ib = Resource*IB` 导致 IR 校验拦截

- **实机症状**：
  - 挽昼·艾尔妲 `eldreda_sunbringer_-_hot_maid_v11_702ee.rar` 在 V4 转换时直接被拦截：`[IR_DANGLING_RESOURCE] 引用了未定义的资源段：ResourceEldredaFaceAIB / FaceBIB / FaceCIB / FaceZAIB`。
- **取证与排查过程**：
  1. 检查源 INI `Eldreda.ini`：`[TextureOverrideEldredaFaceA/B/C/ZA]` 均无 `handling = skip`、无 `drawindexed`，且整包不存在 `[ResourceEldredaFace*IB]` 声明，作者仅通过 `Resource\ZZMI\Diffuse` 切换面部贴图，只是漏删了 `ib = ResourceEldredaFace*IB`。
  2. 追踪 `GeometryMergePass` 与 `DrawLoweringPass.BuildIbRenameMap`：两者均未校验 `ib` 是否在 `Graph.Resources` 中真实存在，导致 `GeometryMergePass` 把它误判为 `StandardGeometry`（发出无 `drawindexed` 的 `handling = skip`），而 `DrawLoweringPass` 把悬空 `ib = ResourceEldredaFaceAIB` 原样发射。
- **根本原因**：
  - DX11 3DMigoto 对未声明的 `ib = <missing>` 静默忽略；V4 几何分类与降低层未剔除不存在或缺失文件的 IB 绑定。
- **通用修复方案**（Commit `0ce11d5`）：
  1. 在 [`GeometryMergePass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/GeometryMergePass.cs) 中过滤 `distinctIbs`，仅保留 `Graph.Resources` 中已声明且非缺失文件的资源，使纯贴图段正确落入 `PureTextureRangeDraw`。
  2. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 中使 `BuildIbRenameMap`（及 `BorrowedSo0Draws` 的 `bIbRename`）仅纳入 `knownResources` 中的真实 IB 资源。
  3. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增合成回归测试 `V4Converter_DropsDanglingUndefinedIbBinding_InPureTextureRangeDraw`。
- **适用边界**：所有作者删掉 IB 资源段改做纯贴图替换、却在 `[TextureOverride*]` 中残留 `ib = Resource*IB` 的 DX11 Mod。

---

### KB-020：`R32_UINT / stride = 4` 形态基础位置缓冲导致 `SkinnedOut` 步长错配与 `CommandList_PreSkin_*` 残留 IA 指令

- **实机症状**：
  - 林德薇恩 `Lindverne Silver Tide full ver 4.1.rar`（默认皮肤）按 `/` 可呼出 2D 交互菜单，但角色保持 100% 原版、所有选项均无效果；且 `d3d12_log.txt` 无 `binding_unavailable` 刷屏。
- **取证与排查过程**：
  1. 实机检查 `pb_pipe_diag.py active-resources`：形态缓冲 `Resource_ns_M74F2_608`（`RWBuffer`, `2,907,240` bytes）和输入缓冲均已加载，但 `BodyA`/`BodyC` 的 IB 与 `Texcoord` 完全未加载。
  2. 检查 `port_v2.ini` 的 `[Resource_Body_Position]`、`[Resource_Body_SkinnedOut]` 与 `[CommandList_PreSkin_Body]`：
     - 源 INI 将 `b007.buf`（`2,907,240` bytes = `72,681 × 40`）声明为 `type = Buffer, format = R32_UINT, stride = 4` 以便形态 CS 按 `uint` 词读取；
     - `PreSkinPlanAssemblyPass` 直接取了 `stride = 4`，算出 `vCount = 2907240 / 4 = 726810`（10 倍），把 `[Resource_Body_SkinnedOut]` 生成为 `stride = 4, array = 726810`、`dispatch = 11357, 1, 1`，与 `generic_lbs_skin_raw40_dx12.cso` 要求的 40 字节 `RWStructuredBuffer<Vertex>` 彻底错配；
     - 同时源 Mod 将 `vb2 = ref ...` / `handling = skip` / `draw = 72681,0` 写在辅助 `[CommandList680]` 内（`isInlineDrawType1Branch == false`），`RewriteDriverStmtsForPreSkin` 未剥离这些 DX11 IA 指令，使其残留进 `[CommandList_PreSkin_Body]`。
- **根本原因**：
  - 绝区零 PreSkin 蒙皮输出顶点记录恒为 40 字节（`float3 pos + float3 normal + float4 tangent`），不能沿用源形态缓冲的 `stride = 4` 词视图步长；且 `cs_preskin_command_list` 内部严禁残留 `draw =`、`handling =` 或 `vb1..vb3`。
- **通用修复方案**：
  1. 在 [`PreSkinPlanAssemblyPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinPlanAssemblyPass.cs) 中对 `posStride < 40` 且字节长度整除 40 的 PreSkin 位置缓冲自动归一化为 `posStride = 40`（精确算出 `vCount = 72681`、`dispatch = 1136`）。
  2. 在 [`PreSkinChainBuilder.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinChainBuilder.cs) 的 `RewriteDriverStmtsForPreSkin` 中，无论是否内联于 `DRAW_TYPE == 1` 分支，均统一剥离 `draw =`、`handling =` 与 `vb1..vb3`。
  3. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增合成回归测试 `V4Converter_NormalizesUint4StridePosBuffer_AndStripsIaDrawStmts_InPreSkinMorphDriver`。
- **适用边界**：所有以 `Buffer<uint>` / `stride = 4` 声明基础位置缓冲或通过辅助 `CommandList` 驱动 `PreSkinMorph` 的 DX11 Mod。

---

### KB-021：`StructuredBuffer<BoneMat>`（48B）骨骼矩阵重写 CS 与 `if` 守卫未被提升致裙摆乱飞

- **实机症状**：
  - 蕾米埃尔 `remielleracequeen.zip` 整体模型与贴图正常，但迷你裙裙摆顶点剧烈乱飞、不随角色双腿正确解算。
- **取证与排查过程**：
  1. 转换日志显示：`[CustomShaderRQSkirtBones]` 被 `UnsupportedEffectPruner` 按「Reads/rewrites captured game pipeline register (`ResourceRQSkirtOrigBones`)」剥离。
  2. 解包检查 `RemielleRaceQueen.ini` 与 `rq_skirt_sb19.hlsl`：
     - `rq_skirt_sb19.hlsl` 是完整的 36 线程弹性裙摆防穿模实时骨骼解算器，输入 `StructuredBuffer<BoneMat> OrigBones : register(t0)`、输出 `RWStructuredBuffer<BoneMat> OutBones : register(u0)`（`BoneMat = 3 × float4 = 48` 字节，与 DX11 `vs-t0` 内存布局完全等价）；
     - 调用点写在 `if DRAW_TYPE == 1` 内部的 `if $rq_skirt_ran == 0 { ResourceRQSkirtOrigBones = ref vs-t0; run = CustomShaderRQSkirtBones; } endif` 守卫中。
  3. 核查 V4 代码发现两处遗漏：
     - `HlslSemanticClassifier.cs` 与 `PreSkinChainBuilder.TryResolveBoneRewriteProducer` 仅识别 `Buffer<float4>` / `RWBuffer<float4>`（Typed），未识别 `StructuredBuffer` / `RWStructuredBuffer`（48B）；
     - `PreSkinChainBuilder.ScanDrawType1BonePasses` 缺少 `case IniIfChainStmt ic:` 递归分支，跳过了一切写在 `if` 块内的骨骼捕获与重写调用。
- **根本原因**：
  - DX11 ZZZ 骨骼调色板（48B/骨）在作者 HLSL 中存在 `Buffer<float4>`（Typed 16B × 3）与 `StructuredBuffer<BoneMat>`（Structured 48B × 1）两种等价视图，V4 原有 `BonePaletteRewrite` 管线只覆盖了前者与顶层语句。
- **通用修复方案**：
  1. 新增通用零售签名 SM6 48 字节骨骼桥接着色器 [`generic_dx12_palette_to_dx11_bones48.hlsl`](file:///d:/ProjectBunny-Test/ModManager/bundled-skills/port-dx12-mods/shaders/generic_dx12_palette_to_dx11_bones48.hlsl) 与 [`generic_dx11_bones48_to_dx12_palette.hlsl`](file:///d:/ProjectBunny-Test/ModManager/bundled-skills/port-dx12-mods/shaders/generic_dx11_bones48_to_dx12_palette.hlsl)（及 `.cso`）。
  2. 在 [`HlslSemanticClassifier.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Reflection/HlslSemanticClassifier.cs) 将 `Structured` + `UavRwStructured` 的 `vs-t0` 重写着色器纳入 `BonePaletteRewriteCompute` 分类。
  3. 在 [`ModExecutionGraph.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/ModExecutionGraph.cs)、[`PreSkinChainBuilder.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinChainBuilder.cs)、[`PreSkinPlanAssemblyPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinPlanAssemblyPass.cs) 与 [`V4PreSkinEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4PreSkinEmitter.cs) 中增加 `UsesStructuredBones48`（`type = RWStructuredBuffer, stride = 48` + 沿用源 `array` 容量）及 `ScanDrawType1BonePasses` 的 `IniIfChainStmt` 递归扫描。
  4. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增合成回归测试 `V4Converter_HoistsStructured48ByteBonePaletteRewrite_InsideIfGuard_ToDx12PreSkin`。
- **适用边界**：所有基于 `vs-t0` 48 字节 `StructuredBuffer<BoneMat>` / `RWStructuredBuffer<BoneMat>` 实时改写裙摆/物理/弹性骨骼矩阵（含 `if` 单帧防重入守卫）的 DX11 Mod。

---

### KB-022：条件隐藏段（`if $var == 1` / `handling = skip`）被压扁为无条件 `handling = skip`

- **实机症状**：
  - 橘福福 `jufufu_casual_v112.zip` 按 `Alt + ↑`（`[KeySwapTail]` 切换 `$Tail = 0, 1`）无反应，尾巴始终隐藏。
- **取证与排查过程**：
  1. 检查源 `Jufufu.ini`：`[TextureOverrideJufufuTail]`（`hash = f8ab3141`）主体为 `if $Tail == 1\n    handling = skip\nendif`。
  2. 检查生成 `port_v2.ini`：`[TextureOverride_Tail_Skip_2]` 直接输出了无条件 `handling = skip`，完全丢弃了 `if $Tail == 1` 分支。
- **根本原因**：
  - `V4SemanticAnalyzer` 将不含 `ib`/`vb`/`ps-t*`、仅含 `handling = skip` 的段统一归类为 `IsSkipOnly = true`；但 `DrawLoweringPass` 直接 `continue` 跳过了 `IsSkipOnly` 段的 AST 降低，且 `V4DrawEmitter` 对所有 `IsSkipOnly` 段硬编码输出单行 `"handling = skip"`。
- **通用修复方案**：
  1. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 中，对包含 `IniIfChainStmt` 与 `handling = skip` 的 `IsSkipOnly` 段执行标准 `PureTexture` 降低（`PureTexDropKeyRegex` 天然保留 `handling = skip`），产出带条件的 `Operations`。
  2. 在 [`V4DrawEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs) 中，若 `pt.Operations` 非空则用 `LoweredDrawOpPrinter.PrintOps(pt.Operations)` 输出条件隐藏体，否则保持无条件 `"handling = skip"`。
  3. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增合成回归测试 `V4Converter_PreservesConditionalGuard_OnSkipOnlyTextureOverride`。
- **适用边界**：所有通过快捷键变量条件控制原版部件（尾巴、配饰、披风、刘海阴影等）显隐的 `IsSkipOnly` DX11 Mod。

---

### KB-023：两阶段面部 `LiveMorphRetargetPipeline` 被单阶段 `PreSkinChainBuilder` 拆单拦截

- **实机症状**：
  - 蕾米埃尔 `lindremi.rar`（林德薇恩换头 + 实时眼部/面部表情重映射）转换时直接报错阻断：`包含自定义 HLSL 着色器（CustomShaderLRRecover），需要人工/AI 适配 DX12 管线`。
- **取证与排查过程**：
  1. 检查源 `Remielle.ini`：`[TextureOverrideRemielleFaceBlend]` 在 `DRAW_TYPE == 1` 中写有 `ResourceLRTargetCurrent = copy vb0` → `run = CustomShaderLRRecover` → `run = CustomShaderLRApply` → `vb0 = ResourceLRLindverneMorphed`，属于标准两阶段 `LiveMorphRetargetPipeline`。
  2. 追踪 V4 管线执行顺序：`PreSkinChainBuilder.Apply` 先于 `V4SemanticAnalyzer.Analyze`（内含 `HlslDx12Shim.BuildLiveMorphRetargetPipelines`）运行；`BuildPreSkinMorphChain` 单独匹配并消费了写 `vb0` 输出的 `CustomShaderLRApply`，把 `[CustomShaderLRApply]` 从图里删掉，导致随后的 `BuildLiveMorphRetargetPipelines` 找不到配对的 `Apply` 段、令 `CustomShaderLRRecover` 落单报错。
- **根本原因**：
  - 单阶段 `BuildPreSkinMorphChain` 未排除「捕获 `vb0`（`copy vb0`）且同驱动链调用第二个非剪枝 `CustomShader`」的两阶段 `LiveMorphRetargetPipeline` 模式。
- **通用修复方案**：
  1. 在 [`PreSkinChainBuilder.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinChainBuilder.cs) 的 `BuildPreSkinMorphChain` 增加守护：若驱动语句含 `Resource* = copy vb0` 且调用了除当前 `morphSec` 外的另一个活跃 `CustomShader`，立即返回 `null` 移交 `V4SemanticAnalyzer` / `LiveMorphRetargetPipeline` 整体接管。
  2. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增合成回归测试 `V4Converter_DefersTwoStageLiveMorphRetarget_FromSingleStagePreSkinMorphChain`。
- **适用边界**：所有采用 `ResourceTarget = copy vb0` + `Recover` + `Apply` 两阶段计算着色器实现实时表情/形态重映射的换脸或跨角色换头 DX11 Mod。

---

### KB-024：跨部件 `copy so0` 借用绘制漏绑生产者 `vb0/vb1/vb2/vb3` 导致借用部位爆面撕裂

- **实机症状**：
  - 星见雅 `星见雅-歌手服.7z` 头发与手臂/袖子正常，但整个躯干、上衣与裙摆严重爆面撕裂成碎三角片（显示腿部肤色碎块）。
- **取证与排查过程**：
  1. 检查源 `Miyabi.ini`：`[TextureOverrideMiyabiBodyBlend]` 捕获 `ResourceBodyVB = copy so0`，随后 `[TextureOverrideMiyabiArmsA]` 先画完自身手臂/腿部 IB，再切换 `ib = ResourceMiyabiBodyAIB` + `vb0 = ResourceBodyVB` + `vb1 = ResourceMiyabiBodyTexcoord` + `vb2 = ResourceMiyabiBodyBlend` + `vb3 = ResourceBodyVB` 绘制腰带、项链、上衣与裙摆。
  2. 检查生成 `port_v2.ini`：`[TextureOverride_Body_BodyA_2Draw]` 在 `ib = Resource_Hair_HairA_2_Borrowed1_Index` 之前完全缺失 `vb0/vb1/vb2/vb3` 切换语句，且借用 IB 格式漏写了 `DXGI_FORMAT_` 前缀（`r16_uint`）。
- **根本原因**：
  - `V4AssetPackager` 已为每个 `BorrowedSo0Draws` 产出包含 `ProducerSkinnedOutRes`、`ProducerTexcoordBlock`、`ProducerBlendBlock` 与独立 `DrawRemap` 的 `MaterializedBorrowedAssets`，但 `DrawLoweringPass` 直接将借用段 `bOps` 展平拼入主 Draw `dp.Operations`，`V4DrawEmitter` 也从未读取这些生产者 IA 绑定与借用 `DrawRemap`，致使借用 IB 用 0..12712 索引错读了宿主的 52706 顶点流。
- **通用修复方案**：
  1. 在 [`V4CompiledPlan.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4CompiledPlan.cs) 新增一等 IR 节点 `BorrowedSo0ScopeOp(int BorrowIndex, IReadOnlyList<LoweredDrawOp> Body)`，并在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs)（含 `EnumerateAllOps`）、[`PresentAndControlFlowPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PresentAndControlFlowPass.cs)（`OptimizeDrawOps`）与 [`LoweredDrawOpPrinter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/LoweredDrawOpPrinter.cs) 中透明遍历。
  2. 在 [`V4AssetPackager.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4AssetPackager.cs) 为 `MaterializedBorrowedAssets` 记录 `BorrowIndex` 并规范化借用 IB 格式为 `DXGI_FORMAT_<FMT>`。
  3. 在 [`V4DrawEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs) 展开 `BorrowedSo0ScopeOp` 时，按 `BorrowIndex` 自动发射生产者 `vb0`/`vb1`/`vb2`/`vb3`、独立 `bAsset.IbRenameMap` 与独立 `bAsset.DrawRemap`（并隔离主 Draw 的 `HasIbAssignInPrimaryOps` 与 `ibRenameMap`）。
  4. 在 [`V4Phase4ThinEmitterAndVerifierTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase4ThinEmitterAndVerifierTests.cs) 新增合成回归测试 `V4Emitter_EmitsProducerIaBindings_ForBorrowedSo0Draw_AndRewritesDeadActiveEqZero`。
- **适用边界**：所有在宿主 IB 绘制段中通过跨部件 `copy so0` 借用另一部位蒙皮顶点流并切换 IB 绘制的 DX11 Mod。

---

### KB-025：死变量 `$active == 0` 热键条件被误改写为倒置条件 `$pb_active > 0 == 0`

- **实机症状**：
  - 星见雅 `星见雅-歌手服.7z` 所有衣物切换热键（`Alt+1/2/5/6`、`F`）在角色站场时全部无反应。
- **取证与排查过程**：
  1. 检查源 `Miyabi.ini`：作者声明了 `global $active` 且从未在任何段赋值 `$active = 1`，热键条件写作 `condition = $active == 0`（在 DX11 下恒真）。
  2. 检查生成 `port_v2.ini`：所有热键均被改写成了 `condition = $pb_active > 0 == 0`（即 `$pb_active == 0`，角色在场时反而为假）。
- **根本原因**：
  - `PresentAndControlFlowPass.ReplaceDeadActiveNodes` 在第一分支排除了 `num.Value == 0 && b.Operator is "==" or "<="`，却未阻断该二元表达式继续落入第三分支 `case IniBinaryExpr b:` 递归改写左操作数 `$active`；结果仅左操作数被替换为 `$pb_active > 0`，拼出了非法倒置表达式 `$pb_active > 0 == 0`。
- **通用修复方案**：
  1. 在 [`PresentAndControlFlowPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PresentAndControlFlowPass.cs) 的 `ReplaceDeadActiveNodes` 中，对未曾被赋予非零值的死 `$*active*` 变量与任意数字字面量的比较（含 `== 0` / `<= 0` 及左右操作数镜像 `0 == $active`）整体替换为 `$pb_active > 0`，不再向内层递归；活跃 `$*active*` 变量仍不受影响。
  2. 在 [`V4Phase4ThinEmitterAndVerifierTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase4ThinEmitterAndVerifierTests.cs) 同一回归单测中同时校验 `$active == 0` 与 `0 == $active && $top == 1` 的重写结果。
- **适用边界**：所有声明了 `$*active*` 却从未赋非零值、并在 `[Key*]` 条件中写 `condition = $active == 0`（或 `0 == $active`）的 DX11 Mod。

---

### KB-026：不同子目录同分辨率同大小 DDS 被 `checkSameLength` 静默覆盖 + 3D 辅助 `ps-t3` 未走 `Helper3D`

- **实机症状**：
  - 艾莲 `艾莲-og清凉-贴图错误.7z` 按 `Y`（切换 `Megalodon` / `GreatWhite` 配色）完全无视觉变化。
- **取证与排查过程**：
  1. 检查源 `Eren.ini`：`[ResourceErenBodyADiffuse.Megalodon]` 指向 `./DDS/Megalodon/ErenBodyADiffuse.dds`（`8,388,756` 字节，`md5=bc678543d5`），`[ResourceErenBodyADiffuse.GreatWhite]` 指向 `./DDS/GreatWhite/ErenBodyADiffuse.dds`（同为 `8,388,756` 字节，`md5=da6883f5de`）；`Hair` 同理。
  2. 检查生成 `port_v2.ini`：两套配色均指向同一个 `PortTextures\ErenBodyADiffuse.dds`（及 `ErenHairADiffuse.dds`），且 `[CommandListLoadHairDiffuse]` 保留了裸 `ps-t3 = ...` 而未降为 `Resource\PB\Diffuse`。
- **根本原因**：
  1. `V4AssetPackager.CopyAsset(..., checkSameLength: true)` 在目标同名文件已存在时仅比较文件长度；相同分辨率与 BC7 压缩格式的换色 DDS 字节长度 100% 相同，触发误去重导致后复制的配色直接被丢弃。
  2. `DrawLoweringPass` 判断辅助段是否为 `Helper3D` 时未纳入「仅由 3D Draw 调用的非 RabbitFX 辅助段」，且 `AnalyzeHelperCommandLists` 的 `StagesPbSlot` 未覆盖 3D-only 辅助段里的 `ps-t3..ps-t6`。
- **通用修复方案**：
  1. 在 [`V4AssetPackager.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4AssetPackager.cs) 移除 `checkSameLength`，改用缓存的 **SHA-256 实际字节内容哈希**判定去重；内容不同必追加 VFS 路径短哈希后缀分文件落盘。
  2. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 区分 `drawOnly3dCmdLists`（仅由 3D Draw 调用、不从 `[Present]`/`[Key*]` 调用的辅助段），统一按 `Helper3D` 降低并把其 `ps-t3..ps-t6` 计入 `pbSlotSetters` 触发自动 `SetTextures` 刷新。
  3. 在 [`V4Phase4ThinEmitterAndVerifierTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase4ThinEmitterAndVerifierTests.cs) 新增合成回归测试 `V4AssetPackager_DisambiguatesSameLengthDifferentSubdirTextures_AndLowers3dHelperPsT3`。
- **适用边界**：所有按子目录存放同名同分辨率换色贴图（如 `ColorA/Diffuse.dds`、`ColorB/Diffuse.dds`）或通过辅助 `CommandList` 切换 `ps-t3..ps-t6` 的 DX11 Mod。

---

### KB-027：跨部位共享 DX11 主贴图图集（耀嘉音 `Hair` 共用 `Legs` 图集）因指纹缺 `knownDx11TextureHashes` 漏分发

- **实机症状**：
  - 耀嘉音 `nsfw__ddeb6.rar` 头发出现杂色条纹、兔耳朵显示异色斑块，而 `Body` 与 `Legs` 正常；转换日志预警 `部位 Hair 未单独绑定主贴图`。
- **取证与排查过程**：
  1. 检查源包：`hebing2\hair\` 仅包含 `yaojiayinhairANormalMap.dds`，无 `Diffuse`/`LightMap`/`MaterialMap`；对照多套耀嘉音 DX11 包确认游戏中耀嘉音默认皮肤 `Hair` 与 `Legs` 共享同一套主贴图图集（Diffuse `e634238a`/`2daa2443`、LightMap `34f0706c`/`b53b2e12`、MaterialMap `883a578f`/`b085765e` 及对应 1024 LOD 哈希）。
  2. 检查 [`astra-yao.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/astra-yao.json)：`Legs` 已登记上述哈希，但 `Hair` 的 `knownDx11TextureHashes` 为 `null`，致使 `Dx11ProfileMatcher` 的 `AllClassicTexByHash` 分发逻辑跳过 `Hair`。
- **通用修复方案**：
  - 补齐 [`astra-yao.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/astra-yao.json) 中默认皮肤 `Hair` 的 `knownDx11TextureHashes`（并补齐 `Body`/`Legs` 1024 LOD 哈希），使所有早期 `this =` 写法耀嘉音 Mod 在转换时自动把 `Legs` 共享图集（含 `$swapvar` 多色分支）完整分发至 `HairA`/`HairB`，重转后 0 警告。
- **适用边界**：所有早期 XXMI 全局 `this =` 写法且多个游戏部位共享同一张贴图图集的角色皮肤。

---

### KB-028：V4 AST 丢弃 `TextureOverride` 段内 DBMT 注释导致多子部件独立贴图全部漏挂

- **实机症状**：
  - 维琳娜时装 `维琳娜时装-og清凉-贴图错误.7z`（`暇时闲影`）胸口残留原版白色蕾丝布片，转换日志报 `Body 未绑定 ps-t3，且源 Mod 仍有 18 个未命中的纯贴图段`。
- **取证与排查过程**：
  1. 检查源 `VeSkin.ini`：为典型 DBMT 导出格式，`[TextureOverride_LOD0.0479bb8f_0]`（`BodyA`, `first=0`）与 `[TextureOverride_LOD0.0479bb8f_1]`（`BodyB`, `first=76431`）各自配有一套 `[TextureOverride_<texHash>]` 覆写段，段内通过注释 `; 0479bb8f-76431-0-DiffuseMap.dds` 与 `; 0479bb8f-10116-76431-DiffuseMap.dds` 标明归属子部件。
  2. 检查 `Dx11ModFrontend.AttachClassicXxmiSiblingTextures`：已内置 `dbmtCommentRegex` 支持该注释格式，但 V4 的 `V4SemanticAnalyzer` 传入的 `effectiveBody` 由 AST 打印而成，分号注释已在 `IniParser` 阶段全部剥离，导致 DBMT 匹配完全失效；随后 `Dx11ProfileMatcher` 在 `Body.knownDx11TextureHashes` 同时命中 `BodyA` 与 `BodyB` 两组不同贴图体时触发多体安全网跳过，最终 `BodyA`/`BodyB` 均无 Diffuse/LightMap/MaterialMap。
- **通用修复方案**：
  1. 在 [`IniAstNodes.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Ast/IniAstNodes.cs) 为 `IniSectionNode` 增加可选字段 `CommentLines`。
  2. 在 [`IniParser.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Ast/IniParser.cs) 解析 `TextureOverride` 段时收集段内分号注释行。
  3. 在 [`V4SemanticAnalyzer.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4SemanticAnalyzer.cs) 构造 `PureTexOverrideInfo` 时保留 `CommentLines`，使 `AttachClassicXxmiSiblingTextures` 的 DBMT 子部件关联与 `.1024` 伴生去重在 V4 完整生效。
  4. 在 [`V4Phase4ThinEmitterAndVerifierTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase4ThinEmitterAndVerifierTests.cs) 新增合成回归测试 `V4SemanticAnalyzer_PreservesDbmtCommentLines_ForMultiSubpartSiblingTextureAttachment`。
- **适用边界**：所有由 DBMT / ZZZ-Mod-Exporter 导出、通过 `; <ibHash>-<indexCount>-<firstIndex>-<Slot>.dds` 注释关联多子部件贴图的 DX11 Mod。

---

### KB-029：`CommandListSkinTexture` 顺序关联串段致 `Face` 全黑 + 纯贴图 `this =` 辅助段未降低

- **实机症状**：
  - 朱鸢 `朱鸳-清凉尻-Hazeker.7z` 与简 `简-Exce - JaneDoe.7z` 头发和身体正常，但整张脸呈纯黑空洞。
- **取证与排查过程**：
  1. 检查朱鸢 `port_v2.ini`：`[TextureOverride_Face_FaceA_1PureTex]` 在 `run = CommandListFaceADiffuse` 后紧跟 `ps-t3 = null`（源自紧随 `[TextureOverrideFaceIB]` 后的冲刺特效隐藏段 `[TextureOverrideZhuYuanDash]` `this = null`），且 `[CommandListFaceADiffuse]` 内仍保留了 DX12 Draw 段无效的裸 `this = ResourceZhuYuanFaceADiffuse.*`。
  2. 检查简 `port_v2.ini`：`[TextureOverride_Face_FaceA_1PureTex]` 将 `Resource\PB\Diffuse` 绑定成了 `ResourceJaneBodyGlowADiffuse`（全黑身体发光图），源自紧随 `[TextureOverrideJane.Head.IB]`（`CommandListSkinTexture`）后的 `[TextureOverrideJaneBodyGlowADiffuse]`。
- **根本原因**：
  1. `V4SemanticAnalyzer` 将纯 `this = null` 特效隐藏段也挂入了 `AssociatedSkinTextureIbHashes`。
  2. `Dx11ProfileMatcher` 在无精确贴图哈希命中、走启发式槽位推断时未校验段名跨部位冲突（放行 `BodyGlow`/`Dash` 挂到 `Face`），且 `hasDisjointExactTexMatch` 跳过了已被 3D 替换的部位、`InferTextureSlotFromSectionName` 未将 `*Glow*` 排除出 `Diffuse`。
  3. `DrawLoweringPass` 未将仅由纯贴图覆写调用的 `this =` 辅助 `CommandList` 以 `PureTexture` + `TargetSlotOverride` 模式降低，且 `V4DrawEmitter` 未对 `partGroup` 内重复 `run =` 去重或为调用 PB 辅助段的纯贴图段补刷 `CommandList\PB\SetTextures`。
- **通用修复方案**：
  1. 在 [`V4SemanticAnalyzer.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4SemanticAnalyzer.cs) 禁止对 `IsPureNullTextureHideBody` 附加 `AssociatedSkinTextureIbHashes`。
  2. 在 [`Dx11ProfileMatcher.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ProfileMatcher.cs) 补齐 `HeuristicTexSectionConflictsWithPart` 跨部位冲突拦截、`*Glow*` 槽位排除与全量 `skin.Parts` 排斥检查。
  3. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 与 [`V4DrawEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs) 自动识别并降低纯贴图 `this =` 辅助段为 `Resource\PB\*`，去重重复 `run =` 并补齐 `CommandList\PB\SetTextures`。
  4. 在 [`V4Phase4ThinEmitterAndVerifierTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase4ThinEmitterAndVerifierTests.cs) 新增合成回归测试 `V4Converter_BlocksNullAndBodyGlowLeakOntoFace_AndLowersPureTexThisHelper`。
- **适用边界**：所有含 `CommandListSkinTexture` 顺序贴图关联、冲刺/特效 `this = null` 段、跨部位 `Glow` 段或通过子 `CommandList` 切换 `this =` 贴图的 DX11 Mod。

---

### KB-030：`elif DRAW_TYPE == 1` 内的 `$active = N` 被丢弃 + `[Present]` 自身自减防抖被误过滤致全部热键失效

- **实机症状**：
  - 维琳娜 `维琳娜-母蕴.7z`（`VelinaDiplomat.ini`）模型显示正常，但所有换装/换色/体型快捷键（`F`、`Alt+;`、`Alt+'`、`Alt+1` 等）完全无响应。
- **取证与排查过程**：
  1. 检查源 `VelinaDiplomat.ini`：顶部声明 `namespace = VelinaDiplomat`，`[TextureOverrideVMUpperBlend]` 在 `if DRAW_TYPE == 2 || DRAW_TYPE == 4 ... elif DRAW_TYPE == 1` 中写 `$active = 2`，`[Present]` 中写 `post $active = $active - 1`（2 帧倒计时防抖）。
  2. 检查生成 `port_v2.ini`：全部 `[Key*]` 条件为 `condition = $ns_VelinaDiplomat_active > 0`，但 `CommandList_PreSkin_Body`/`Part4` 与绘制段均未写入 `$ns_VelinaDiplomat_active`，导致其恒为 `0`。
- **根本原因**：
  1. `Dx11ModFrontend.ExtractTopLevelFlagAssignments` 仅对 `if DRAW_TYPE == 1` 解除嵌套阻塞，遇到 `elif DRAW_TYPE == 1` / `else if DRAW_TYPE == 1` 时一律压入 `true` 阻塞标志，直接丢弃了该分支内的 `$active = 2`。
  2. `Dx11ModFrontend.FilterHoistableActiveFlags` 规则 3 检查 `[Present]` 赋值右值是否出现 `$flag`，但未排除「左值即自身（`LHS == $flag`）」的倒计时自减语句 `post $ns_*_active = $ns_*_active - 1`，将带命名空间的 `$ns_VelinaDiplomat_active` 误判为跨变量边沿追踪标志并剔除。
- **通用修复方案**（Commit `435172d`）：
  1. 在 [`Dx11ModFrontend.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ModFrontend.cs) 的 `ExtractTopLevelFlagAssignments` 中对 `elif / else if DRAW_TYPE == 1` 同样放行提取，完整保留原始赋值（如 `= 2`）。
  2. 在 `FilterHoistableActiveFlags` 规则 3 中记录 `(Lhs, Rhs)` 并在 `Lhs == flag` 时跳过过滤，仅在**其他变量**读取 `$flag`（如 `post $prev_ult_state = $ult_active`）时将其视为瞬态状态标志。
  3. 在 [`V4Phase4ThinEmitterAndVerifierTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase4ThinEmitterAndVerifierTests.cs) 新增合成回归测试 `V4Converter_HoistsNamespacedActiveFlag_WithPresentSelfDecrementCountdown`。
- **适用边界**：所有在 `elif DRAW_TYPE == 1` 中赋值 `$active = N` 或在 `[Present]` 中使用 `post $active = $active - 1` 倒计时防抖（含 `namespace` 前缀）的 DX11 Mod。

---

### KB-031：复合 `DRAW_TYPE == 1 && $var` 变体抹除、外层 `drawindexed = auto` 漏绘、非穷举 `if` 误屏蔽同级贴图与独立子 INI 附加 RabbitFX 发光丢失

- **实机症状**：
  - 星见雅 `星见雅-虚狩套[增加切换]v1.zip`（含 14 组发型变体 + `MiyabiFX\MiyabiFX.ini` 呼吸发光子 INI）在转换预检与实机测试中先后暴露 5 类结构问题：
    1. `[CommandList_PreSkin_Part3]` 出现 `if 1 == 1 / elif 1 == 1`，导致 14 套发型变体（`$controlHair` / `$Hair` / `$Bangs`）死码；
    2. `Part3A`（`$controlHair == 0`）漏掉 `drawindexed = auto` 且丢失 `MiyabiHairADiffuse/LightMap/MaterialMap`；
    3. `Part3B` 绘制段透出无意义的 `match_priority = 0`；
    4. 独立子文件 `MiyabiFX\MiyabiFX.ini` 挂在 `09a2bbd1`/`1a3644e7`（主贴图哈希）和 `bc586fd9`（Legs VB 哈希）上的 `ps-t17 = ResourceMiyabiFX` 呼吸发光完全丢失。
- **取证与排查过程**：
  1. 源 `Miyabi.ini` 在 `[TextureOverrideMiyabiHairBlend]` 中写复合条件 `if DRAW_TYPE == 1 && $controlHair == 0/1/2`，`Dx11ModFrontend.ExtractVbVariants` 直接将整条含 `DRAW_TYPE == 1` 的条件置空为 `1 == 1`。
  2. `[TextureOverrideMiyabiHairIB]` 外层写了 `drawindexed = auto`，`[TextureOverrideMiyabiHairA]` 的 `$controlHair == 0` 分支只绑 `ib =` 未写 `drawindexed`，而 `$controlHair == 1/2` 分支写了显式 `drawindexed = auto`；若粗暴复用 `AppendDrawAutoAfterConditionalIb` 会在内嵌 `if $swapHairColor` 前产生双重绘制。
  3. `CollectPreFirstDrawBoundPsSlots` 将同一 `bound` 集合传入所有非穷举 `if` 分支，导致后方 `if $controlHair == 1` 的 `ps-t3/t5/t6` 污染前置集合，把 `$controlHair == 0` 所需的同级 `SiblingTextures` 误跳过。
  4. `MiyabiFX\MiyabiFX.ini` 不含 `this =`，仅通过 `ps-t17` + `$\RabbitFX\*` + `CommandList\RabbitFX\Run` 叠加发光，且挂在已 3D 替换部件的贴图哈希与 VB 哈希上：`Dx11ProfileMatcher` 对 `replacedPartIbs` 跳过了贴图哈希匹配且未匹配 VB 哈希，而 `DrawLoweringPass` 在 `PureTexture` 模式下直接跳过 RabbitFX 路由并被 `ShouldDropExternalStatementLine` 丢弃。
- **根本原因**：
  1. `ExtractVbVariants` 缺少只剥离 `DRAW_TYPE == 1` 合取项的 `StripDrawTypeClause` 逻辑。
  2. `DrawLoweringPass.LowerIfChain` 缺少「外层 IB 包装段有 `drawindexed = auto` 时，仅对 depth-0 绑定了 `ib` 但自身无显式 draw 的分支在末尾补一次 draw」的精准通道。
  3. `CollectPreFirstDrawBoundPsSlots` 对 `IniIfChainStmt` 未按数据流做「必达赋值（仅穷举含 `else` 时的分支交集）」分析。
  4. 独立子 INI 中的附加型 RabbitFX 覆写（无 `this =`）缺少精确同级贴图哈希 / 已知贴图哈希 / VB 哈希三路归属，以及 `DrawLoweringPass` 1b 内联时的 RabbitFX 路由、去重、`usesRabbitFx` 传播与禁止重发独立 `PureTex` 守卫。
- **通用修复方案**（Commit `70e1391`）：
  1. [`Dx11ModFrontend.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ModFrontend.cs)：`ExtractVbVariants` 新增 `StripDrawTypeClause`，仅剔除 `DRAW_TYPE == 1` 合取子句并完整保留 `$controlHair == N` 等业务条件。
  2. [`PreSkinPlanAssemblyPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinPlanAssemblyPass.cs)：清理多变体 `texcoordBlock` 中的 `match_*` / `handling*` 头指令。
  3. [`Dx11ProfileMatcher.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ProfileMatcher.cs)：新增 `IsAdditiveRabbitFxOverlay`，允许独立子 INI 的附加型 RabbitFX 覆写通过已命中 3D 绘制段的同级贴图哈希、`KnownDx11TextureHashes` 或 `KnownDx11VbHashes` 精确挂载到对应 3D 部件。
  4. [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs)：新增 `IbWrapperHasDrawAuto` 分支末尾单次补绘；`CollectPreFirstDrawBoundPsSlots` 改为每分支独立扫描、仅含 `else` 穷举时取交集；提取 `TryLowerRabbitFxAssignment` 同时支持 `PureTexture` 与 `Draw3D` 模式，并在 1b 内联时开启 `EnableRabbitFxRouting`、去重同部位 LOD 副本、向上传播 `usesRabbitFx` 并屏蔽重复独立 `PureTex` 发射。
  5. [`V4Phase4ThinEmitterAndVerifierTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase4ThinEmitterAndVerifierTests.cs)：新增合成回归测试 `V4Converter_PreservesCompoundDrawType1VariantConds_AndFlushesWrapperAutoIbBranch`（覆盖全部 5 项修复，全量 Release 单测 **402 / 402 通过**）。
- **适用边界**：所有含复合 `DRAW_TYPE == 1 && <cond>` 多变体、`drawindexed = auto` 包装混合显式 draw、条件分支局部覆写贴图，以及独立子 INI 附加 RabbitFX 发光/镂空层的 DX11 Mod。
- **附注（原作者 INI 自身已知现象）**：该 Mod 原版 `MiyabiFX.ini` 中 `]` 键条件误写为 `$maxBrightness < 0.0`、`=` 键误写为 `$bodyPaint = 0,1 - $bodyPaint`，且 `MiyabiFX.dds` 发光区域（占 0.24%）主要位于背面后领与背饰；实机验证 `[` / `.` 与背面呼吸发光、`6` / `7` 胸牌及全部 14 组发型变体均正常生效。

---

### KB-032：`if` 条件块内的自定义 LBS 蒙皮调用被漏检，致附属部件错用 `Body` 顶点缓冲穿模

- **实机症状**：
  - 林德薇恩逆兔女郎 `sunbringerlindvernebunny_5067c_-5aVoR8.7z`（`SunbringerLindverneBunny.ini`）进入游戏后胸口位置有异形网格穿模，同时原版头角与后脑发夹错乱。
- **取证与排查过程**：
  1. 源 `SunbringerLindverneBunny.ini` 使用两套独立自定义 LBS 计算蒙皮（共享 `Shader/LindBunnySkinning.hlsl`）：`Body`（`9d012702` / `c0975bbf`，159,950 顶点）在顶层无条件调用 `run = CommandListLindBunnyCSPose`；`Part3`（头角 + 颈部毛领，`482b0998` / `41a44a7a`，4,723 顶点）在 `[TextureOverrideLindverneHornsPosition]` 中将 `handling = skip` 与 `run = CommandListLindHornsCSPose` 包裹在 `if $neck_fur == 0 || $horns == 1` 条件块内。
  2. 转换告警提示 `TextureOverrideLindverneHornsPosition(482b0998)` 未命中指纹（尽管 `482b0998` 已存在于 `profiles/lindverne.json` 的 `Part3.knownDx11VbHashes`），生成的 `port_v2.ini` 将 `Part3` 的 `[Resource_Part3_v1_Position]` / `Blend` 错误绑定为 `Body` 的 `LindBunnyPos_Lind.buf` / `LindBunnyBlend.buf`（`array = 159950`），而 `Texcoord` 与 `IB` 仍是 4,723 顶点的 `LindHorns*`，导致 `Part3` 骨骼去蒙皮身体的前 4,723 个顶点并在胸口穿模。
- **根本原因**：
  - `V4SemanticAnalyzer` 识别 `CustomLbsSkinning` 入口时仅执行 `sec.Statements.OfType<IniRunStmt>()` 扫描顶层语句，未递归遍历 `IniIfStmt` 条件块内的 `run =`（紧邻子段扫描已使用 `EnumerateAllStatements(...)`），导致带开关条件的自定义 LBS 部件无法生成独立 `VbGroupInfo`，并在合并阶段回退错用全包其他部件的顶点/权重缓冲。
- **通用修复方案**：
  1. 在 [`V4SemanticAnalyzer.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4SemanticAnalyzer.cs) 第 336 行将 `sec.Statements.OfType<IniRunStmt>()` 改为 `EnumerateAllStatements(sec.Statements).OfType<IniRunStmt>()`。
  2. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增合成回归测试 `V4Converter_RecognizesConditionalCustomLbsSkinning_PerPartWithoutCrossPartFallback`（全量单测 **403 / 403 通过**）。
- **适用边界**：所有在 `[TextureOverride*Position]` 内通过 `if` / `elif` 条件分支触发自定义 LBS 计算着色器蒙皮（`CustomLbsSkinning`）的多部件 DX11 Mod。

---

### KB-033：混合 `so0` 跨部件借用经 `CommandList` 间接绘制漏拆致炸模 + 条件分支内 `SetTextures` 误判致贴图全退原版

- **实机症状**：
  - 浮波柚叶 `浮波柚叶 处男杀手.zip`（默认皮肤 `Yuzuha.ini`）初始转换进游戏严重建模炸裂；修复跨部件借用后模型完全恢复正常，但全身衣服与头发仍错贴原版红白校服/黑白头发贴图。
- **取证与排查过程**：
  1. 源 `Yuzuha.ini` 在 `[TextureOverrideYuzuhaOutfitBlend]`（`Body` `0db66603`）保存 `ResourceBodyVB0 = ref so0`，在 `[TextureOverrideYuzuhaOutfitA]`（`5144c409`）仅写 `run = CommandListSkinTexture`（无 `ib =` / `drawindexed`）；而在 `Legs` 的 `[TextureOverrideYuzuhaSkinA]`（`73757570`）里先 `ib = ResourceYuzuhaSkinAIB` + `run = CommandListYuzuhaSkinA`，再于中段切 `ib = ResourceYuzuhaOutfitAIB` + `vb0 = ResourceBodyVB0` + `run = CommandListYuzuhaOutfitA`。
  2. 原转换产物漏生成 `PreSkin_Body` 且未拆分 `LegsA` 借用块，剥离 `vb0/vb2/vb3` 后让 `Body` 索引套用 `Legs` 顶点流致炸模。
  3. 拆模修复后检查 `port_v2.ini` 的 `[CommandListRunSlotFix]`：仅在 `if CommandListSlotFix !== null` 分支有 `run = CommandList\PB\SetTextures`，在 `else` 分支（DX12 实际执行分支）虽将 `ps-t3..t6` 改写为 `Resource\PB\*`，但调用方 `LegsA`/`HairA`/`HairB` 在 `run = CommandListRunSlotFix` 后均未补发 `run = CommandList\PB\SetTextures`。
- **根本原因**：
  1. `Dx11ProfileMatcher.RedirectPureSo0BorrowedDrawsToProducerPart` 仅检查字面 `^drawindexed\b` 来定位前半段绘制，未识别 `ib =` 后经非贴图辅助 `run = CommandList...` 间接绘制的混合借用段；同时 `occupiedPartIbs` 与替换逻辑未排除无自身 `ib =` / `drawindexed` 的纯贴图空壳占位段。
  2. `DrawLoweringPass.FlushesSetTextures` 使用 `EnumerateAllStmts(stmts)` 递归扫描整段，将 `if` 条件分支内的 `SetTextures` 误判为整段必然刷新，导致 `pbSlotSetters` 漏标该 `CommandList`（`V3ScheduleEmitter` 同理）。
- **通用修复方案**：
  1. [`Dx11ProfileMatcher.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ProfileMatcher.cs)：新增 `HasOwnMeshDraw` 与 `IsTextureHelperCommandList`，放宽混合 `so0` 借用前半段绘制判定以支持 `run = CommandList...`，并在 `occupiedPartIbs` 与占位替换中排除纯贴图空壳段。
  2. [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 与 [`V3ScheduleEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/V3ScheduleEmitter.cs)：仅将**无条件顶层**（`depth == 0`）的 `run = CommandList\(?:ZZMI|PB)\SetTextures` 视为必然刷新，确保条件分支内刷新的辅助段由调用方在绘制前安全补刷 `CommandList\PB\SetTextures`。
  3. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增 2 项回归测试（`V4Converter_SplitsHybridSo0BorrowedDraw_WhenPrefixUsesCommandListAndProducerHasTextureStub`、`V4Converter_FlushesSetTexturesAfterCommandList_WhenSetTexturesIsOnlyInsideConditionalBranch`），全量单测 **406 / 406 通过**。
- **适用边界**：所有在混合借用段中使用 `run = CommandList...` 间接绘制、`Body` 侧留有纯贴图占位段，或在 `[CommandListRunSlotFix]` 等辅助段里以 `if CommandListSlotFix !== null ... else ps-t3 = ... endif` 条件分支刷贴图的 DX11 Mod。

---

### KB-034：浮波柚叶 `晴空化狸` 皮肤指纹缺少 `Body` DX11 贴图哈希致主/光照/材质贴图全漏绑

- **实机症状**：
  - 浮波柚叶 `Yuzuha_C1-yyzj-.rar`（皮肤 `晴空化狸`）转换后仅法线贴图生效，身体主贴图（31 套 `$T = 0..30`）、光照图与材质图全部未拷入 `PortTextures\` 且回退原版贴图。
- **取证与排查过程**：
  1. 源 `Yuzuha_C1.ini` 仅将法线贴图（`AT4..DT4`）内联在 `IB` 段 `ps-t4 = ...`，其余 Diffuse（`4f4c2b65` / `7fc53810`）、LightMap（`c3e64779` / `ac06a4c8`）、MaterialMap（`ac2f3dcb` / `58fd94ec`）均为独立 Hash 纯贴图段（含 `.1024` 变体）。
  2. 核查 `profiles/yuzuha-ukinami.json` 发现 `晴空化狸` → `Body` 的 `knownDx11TextureHashes` 为 `null`，导致 6 个纯贴图段全部未命中。
- **通用修复方案**：
  1. 在 [`profiles/yuzuha-ukinami.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/yuzuha-ukinami.json) 为 `晴空化狸` → `Body` 补齐 `knownDx11Hashes`（`b298482d`）、`knownDx11VbHashes` 及上述 6 个 `knownDx11TextureHashes`（`ps-t3` / `ps-t5` / `ps-t6`），同步至 `publish\profiles\` 与本地指纹目录。
  2. 在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增回归测试 `V4Converter_MatchesYuzuhaTanukiBodyDx11TextureHashes`。
- **适用边界**：所有基于浮波柚叶 `晴空化狸` 皮肤且使用 Hash 纯贴图段的 DX11 Mod。

---

### KB-035：跨部件 `vs-cb1` 借用重定位致腰部着色器色差接缝 + `d3d12.dll` 图形 `vs-cb*` 漏查跨 Draw 拷贝快照

- **实机症状**：
  - 薇薇安 `[LL] Vivian下半身肤色出错，发色出错.zip`（`Vivian Ultimate.ini`）腰部出现一条锐利的水平明暗/阴影色差接缝（几何顶点 58 处腰环误差 `< 1e-3`、法线点积均值 `0.9998`，无几何裂隙，四张 `VivianBodyA` 贴图完全一致）。
  - 改为原地保留在 `Body` 绘制并绑定 `vs-cb1 = ResourceVivianHeadCaputreCB1` 后，下半身整块消失；注释掉 `vs-cb1` 后肤色接缝彻底消失但下半身位置偏移。
- **取证与排查过程**：
  1. 源 `Vivian Ultimate.ini` 在 `[TextureOverrideVivianHeadA]`（`c4eb6168` → DX12 `be6302cd`）拷贝 `ResourceVivianHeadCaputreCB1 = copy vs-cb1 unless_null` 与 `vb0`，随后在 `[TextureOverrideVivianBodyA]`（`cd609d98` → DX12 `c1500c51`）中原地绘制下半身，使上下半身共享同一套 Body/Skin PixelShader 与 `ps-cb*`，同时用 `vs-cb1` 保持下半身与 Head 骨架根节点变换一致。
  2. Converter V4 原 `CrossPartBorrowPass.RelocateVsCb1BorrowedDraws` 将下半身整段迁入 `be6302cd`（Head/Hair 着色器），造成上下半身 `ps-cb*` 光照参数不一致而出现腰部色差线。
  3. 改为原地保留后，排查 `d3d12.dll` 的 `DX12CommandListExecutor.h` 发现：图形阶段执行 `vs-cb* = Resource*` 时仅查询当前 Draw 的 `mComputeSession->snapshots` 与静态文件资源，从未查询 `FindInputBufferSnapshot`（`recording` / `frameBuffers` / `persistentCopySnapshots`），查不到且无 `unless_null` 时直接调用 `ApplyGraphicsCbvNull` 清零 `vs-cb1` 导致下半身顶点塌缩消失；且 `FindPersistentCopySnapshot` 在同命令列表未提交前因 `!entry.submitted` 拒绝读取。
- **通用修复方案**：
  1. **ModManager / Converter V4**：在 [`CrossPartBorrowPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/CrossPartBorrowPass.cs)、[`GeometryMergePass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/GeometryMergePass.cs)、[`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs)、[`V4CompiledPlan.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4CompiledPlan.cs) 与 [`V4AssetPackager.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4AssetPackager.cs) 实现「原地 `vs-cb1` 跨部件借用」：源部件 `SkinnedOut` 保持持久缓冲、借用绘制留在消费者段继承其 `ps-cb*` 并为 `vs-cb* = Resource*` 自动补 `unless_null`；新增单测 `ConvertToDx12Zip_InPlaceVsCb1BorrowInheritingConsumerShader_StaysInConsumerWithPersistentSkinnedOut`（**407 / 407 通过**）。
  2. **DX12 运行时 (`d3d12.dll`)**：在 [`DX12CustomCompute.h`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12CustomCompute.h) / [`DX12CustomCompute.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12CustomCompute.cpp) 新增 `DX12TryGetInputBufferSnapshot` 并放行同命令列表已录制拷贝（`entry.dirtyOnList == currentListId`），接入 [`DX12CommandListExecutor.h`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12CommandListExecutor.h) 图形 CBV 绑定路径，实机验证腰部色差接缝彻底消除且下半身位置/动作完全贴合。
- **适用边界**：所有通过 `ResourceX = copy vs-cb1` + `vb0 = ResourceY` 在消费者绘制段原地借用另一部件骨架与根节点变换、以继承消费者 `ps-cb*` 材质/光影参数的 DX11 Mod。

---

### KB-036：共享部位切换皮肤时 PreSkin Resize 缓存残留致原皮/泳装头发炸裂 + 多部件合并骨架 `$v4_sa0_done` 与跨部件并发蒙皮致黑皮剧烈振动

- **实机症状**：
  - 蕾米埃尔 `[LL] Remielle Ultimate Alpha - LEWDHAND Ver.zip`（皮肤 `月夜密语面纱`，源 INI `RemielleBlack_MT.ini`）安装后出现两类问题：
    1. 切换回**原皮**（`default`）或**泳装/冬羽皮**（`影栖冬羽`）时，头发炸裂成尖锐粉色三角面；
    2. 在**黑皮**（`月夜密语面纱`）下，角色全身出现高频剧烈振动/抖动。
- **取证与排查过程**：
  1. **头发炸裂**：核查 `profiles/remielle.json` 发现蕾米埃尔 4 套皮肤共用同一套 `Hair`（`ib=06cbb285`, `t0=4313e19a`, `t1=ed260e07`, `bone=91`）与 `Wings`（`ib=b37e3b59`）。切黑皮时 `gPreSkinOutputResizeCache` 缓存了 `nativeU0 -> 12,186 顶点` 重定向；切回原皮/泳装皮时 `CommandList_PreSkin_Hair` 皮肤门控正确跳过了 `CustomShader_Hair_Skin` 令原版 PreSkin 写回 7,246 顶点，但 `DX12ModResolvePreSkinOutputResizeByGpuVaWithSummary` 在 `gPreSkinOutputResizeMap` 未命中时回落到 `gPreSkinOutputResizeCache` 并继续返回已失效的黑皮 12,186 顶点缓冲，与原版 7,246 顶点 `IB` 错配炸裂。
  2. **黑皮剧烈振动**：实测 `RemielleBlackBodyBlend.buf`（242,110 顶点）与 `RemielleBlackLegsnBackBlend.buf`（94,220 顶点）均同时引用 261 根合并骨架（`v4_sa0`）。旧版 `V4PreSkinEmitter` 生成的 `[CommandList_V4_SkelBarrier_sa0]` 存在三重缺陷：① `$v4_sa0_done == 1` 在同帧或多线程 worker 命令列表再次触发 PreSkin 时直接跳过蒙皮，导致 `ExecuteNativePreSkinCommandList` 返回 `false` 回退原版蒙皮并与 Mod 蒙皮来回振荡；② 屏障内跨部件同时派发 `CustomShader_Part4_Skin` 与 `CustomShader_Body_Skin`，造成多线程命令列表并发抢写同一持久 `SkinnedOut` UAV；③ `Resource_V4_sa0_MergedDx11Bones` 与 `Resource_V4_sa0_MergedDx12Palette` 缺少 `compute_scope = command_list`，导致帧间与命令列表间写读竞争。
- **通用修复方案**：
  1. **DX12 运行时 (`d3d12.dll`)**：在 [`DX12ModRuntimeInternal.h`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12ModRuntimeInternal.h) 为 `DX12PreSkinOutputResizeCacheEntry` 增加 `bool redirectSuppressed = false;`，在 [`DX12PreSkinRuntime.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12PreSkinRuntime.cpp) 新增 `SuppressPreSkinOutputResizeForOriginalResource`：当 `ExecuteNativePreSkinCommandList` 中 `DX12RunNamedDispatchCommandList` 返回 `false`（皮肤门控跳过替换）时，立即抑制该 `nativeU0` 的缓存重定向、重建缓存区间并清理活动 resize 映射；再次命中 Mod PreSkin 时在 `AcquirePreSkinOutputResizeCacheEntry` 自动解除抑制并递增版本号。3 套非 SwapChain WARP GPU 审计全绿（`EXIT=0`）。
  2. **ModManager / Converter V4**：在 [`V4CompiledPlan.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4CompiledPlan.cs)、[`PreSkinPlanAssemblyPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinPlanAssemblyPass.cs) 与 [`V4PreSkinEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4PreSkinEmitter.cs) 中：① 为 `MergedDx11Bones` / `MergedDx12Palette` 启用 `compute_scope = command_list`；② 移除 `$v4_<cid>_done` 门控与跨部件皮肤派发，采用单调锁存 `$v4_<cid>_cap_*` 消除帧序死锁；③ 每个目标部件在自身的 `CommandList_PreSkin_<Part>` 中调用 `CommandList_V4_SkelBarrier_<cid>` 并以 `if $v4_<cid>_ever_ready == 1` 仅派发自身蒙皮着色器。同步更新单测 `V4_MultiPartSkeletonAssembly_EndToEnd_GenericBarrierAndMergedBoneCeiling`（**407 / 407 通过**），实机验证黑皮零振动且原皮/泳装皮头发完全正常。
- **适用边界**：① 所有跨皮肤共用 `Hair`/`Wings` 等部位且由皮肤门控动态启停 PreSkin 的 DX12 Mod；② 所有使用 V4 `MultiPartSkeletonAssembly` 多部件合并骨架的 DX11→DX12 转换 Mod。

---

### KB-037：未定义 `run = CommandList*` 悬空调用阻断 V4 转换校验

- **实机症状**：
  - `德蕾琪娜.7z` 与 `[幽魂小猫]柚叶 恶魔之心 H.7z` 在 Converter V4 转换校验阶段报「引用了未定义的 CommandList」错误而被阻断无法输出。
- **取证与排查过程**：
  1. 检查源 DX11 INI 发现作者在删减可选模块或复用模板时，保留了指向不存在段名的 `run = CommandList...` 悬空调用（DX11 3DMigoto 运行时对未定义 `run =` 静默忽略，而 V4 `PortIniValidator` 严格校验所有 `run =` 目标是否存在）。
- **通用修复方案**：
  1. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 中，对指向既非内置库（`CommandList\PB\*` / `CommandList\ZZMI\*` / `CommandList\RabbitFX\*`）也未在合并后 INI 定义的悬空 `run = CommandList*` 自动安全剪枝，不再向最终 `port_v2.ini` 发射无效调用。
  2. 重新发布 `publish\pbmm.exe` 后，`德蕾琪娜.7z` 与 `[幽魂小猫]柚叶 恶魔之心 H.7z` 均一次通过 V4 校验并正常安装进游戏。
- **适用边界**：所有在源 DX11 INI 中残留未定义 `run = CommandList*` 悬空调用的 Mod。

---

### KB-038：`[CustomShader]` 延迟回退路径跳过 `SetShaderConstant` / VM / `post clear` 导致 2D 菜单缩成 `52×52` 小方块

- **实机症状**：
  - `[幽魂小猫]柚叶 恶魔之心 H.7z`（`yuzuha-ukinami-h-c3796b-v4`）在游戏内按 `H` 弹出菜单时，原本 `848×1200` 的竖版 `PortTextures\Menu.png` 被挤压成屏幕中央偏下的一个约 `52×52` 像素粉色小方块。
- **取证与排查过程**：
  1. 查看 `d3d12_log.txt` 发现同目录另一已安装 Mod（`remielle-ll-remielle-ultimate-alpha-lewdhand-ver-v4`）在 `[Present]` 中绑定了 `vb0 = ResourceLLHandNoActionVB`，导致 `DX12PresentProgram` 触发 `event=rejected reason=needs_game_input_layout`，所有 `[Present]` 内的 2D `CustomShader` 全部回退到延迟元素执行路径（`event=element_deferred` → `event=element_drawn`）。
  2. 核查 `yuzuha-ukinami-h-c3796b-v4\port_v2.ini`：`x87 = $norm_width`、`y87 = $norm_height`、`z87 = $img_x`、`w87 = $img_y` 写在 `[CustomShaderDraw]` 内部而非 `[Present]` 中（同期安装的 `jane-doe-og-zzyj-3ab5c2-v4`、`yuzuha-ukinami-yuzuha_c1-yyzj-v4` 亦为相同写法）。
  3. 排查 `d3d12.dll` 源码定位到 [`DX12CommandListExecutor.h`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12CommandListExecutor.h) 的 `RunRegisteredCustomShaderElement`：在非 `deferredPresetBody` 分支仅遍历 `SetShaderResource` 与 `Draw`，**完全跳过了 `SetShaderConstant`、`VariableAssignment`、`LocalVariableAssignment`、`ControlFlow`、`HandlingAbort` 与 `PostOnly`/`PostVariableAssignment`（含 `clear = ps-t100`）**；`IniParams[87]` 因此沿用了另一 Mod（`drekina-66cc66-v4`）残留的 `52 / $ww × 52 / $wh` 尺寸。同时 [`DX12Presets.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12Presets.cpp) 的 `PrepareDeferredPresetDraw` 也漏处理了 `Kind::SetShaderConstant`。
- **通用修复方案**：
  1. **DX12 运行时 (`d3d12.dll`)**：
     - 在 [`DX12CommandListExecutor.h`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12CommandListExecutor.h)（`RunRegisteredCustomShaderElement`）中：新增 `hasVmActions` 判定与 `CommandVmRunScope` 顺序执行，统一通过 `ApplyVmAction(action, false, false)` 执行 `SetShaderConstant`、变量赋值与控制流；补齐 `SetShaderResource` 覆盖/非调用方空槽清理；为每次 `Draw`（含多 Draw 与隐式四边形兜底）实时抓取 `SnapshotDx12ElementIniParams()`；并在绘制后执行 `PostOnly`/`PostVariableAssignment`/`clear` 清理。
     - 在 [`DX12Presets.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12Presets.cpp)（`PrepareDeferredPresetDraw`）中补齐 `Kind::SetShaderConstant` 到 `ApplyDx12CommandVmAction`。
  2. 编译部署 `d3d12.dll`（`SHA256: B93F324FF503B8CAB9A2B63CF3E9D625E27DFA1A30007ED42352ADD3ED5B073E`）至游戏目录与 `publish\runtime\` 并同步更新 `runtime-meta.json`，实机验证柚叶 `H` 键菜单尺寸与交互完全恢复正常。
- **适用边界**：所有在 `[CustomShader*]` 内部写入 `xN/yN/zN/wN` 常量、变量或 `clear = ps-t*`，且因同屏其他 Mod 导致 `DX12PresentProgram` 回退到延迟元素执行路径的 2D UI / 菜单 Mod。

---

---

### KB-039：`Resource\ZZMI\WengineFX` / `GlowGradient` 被 `ZzmiSlotTargetRegex` 漏放行致实战肩膀爆亮与发光错位

- **实机症状**：
  - 林德薇恩-HC 进入实战触发专武效果时，肩膀与锁骨皮肤一片红白爆亮，裙底边缘发亮；艾尔妲-HC 披风缺少对应专武光效。
- **取证与排查过程**：
  1. 源 `0Lindverne.ini` 与 `0Eldreda.ini` 均通过 `Resource\ZZMI\WengineFX = ref Resource*WengineFX` 绑定了匹配 Mod 新 UV 的专武发光遮罩贴图，但 V4 生成的 `port_v2.ini` 与 `PortTextures\` 完全丢失了该贴图。
  2. 核查 `DrawLoweringPass.cs`：`TryMapSemanticToPbSlotResource` 已支持 `WengineFx*` / `GlowGradient` → `Resource\PB\GlowMap`，但入口正则 `ZzmiSlotTargetRegex` 仅放行 `(Diffuse|NormalMap|LightMap|MaterialMap|GlowMap)`；且 `Dx11ConverterIr.ResolveTextureSlot` 未将 `WengineFx*`/`GlowGradient` 映射到 `ps-t7`。
- **根本原因**：
  - 入口正则漏写 `WengineFx\d*`、`GlowGradient`、`GlowMap\d*`，导致所有非 `EmptyGlowMap` 的自定义专武发光贴图被前端静默丢弃，游戏继续把原版 UV 发光遮罩贴在 Mod 新 UV 上。
- **通用修复方案**：
  1. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 扩展 `ZzmiSlotTargetRegex` 支持 `GlowMap\d*|GlowGradient|WengineFx\d*`。
  2. 在 [`Dx11ConverterIr.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ConverterIr.cs) 修正 `ResolveTextureSlot` 与 `CollectBoundPsSlots`，正确映射到 `ps-t7`。
  3. 在 [`V4Phase5StaticSlotTruthTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase5StaticSlotTruthTests.cs) 补充回归单测 `V4_PrintTextOverlay_AndWengineFx_SynthesizesDdsAndMapsGlowMap`。
- **适用边界**：所有携带自定义 `WengineFX` / `GlowGradient` / `GlowMap2..3` 贴图的 DX11 角色 Mod。

---

### KB-040：特殊半透明子网格（林德薇恩 `BodyC`）`ps-t5` 非标准 `LightMap` 槽致背面纯品红 `#FF00FF`

- **实机症状**：
  - 林德薇恩-HC 正面裙底半透明蕾丝正常，但从背面看裙底边缘变成两片刺眼纯品红 `#FF00FF`；若强制去掉全套 `SetTextures` 或仅绑 `Diffuse`，品红消失但半透明蕾丝退化为实心灰。
- **取证与排查过程**：
  1. DX11 原版实机对照确认正面与背面均为半透明渐变蕾丝。
  2. DX12 四象限热重载验证：`MaterialMap`（`ps-t6`）携带半透明遮罩，而向 `BodyC` 写入 `LightMap`（`ps-t5`）必然导致背面纯品红；仅去掉 `BodyC` 的 `LightMap` 后，正面半透明、背面颜色和大腿环镂空全部恢复正常。
- **根本原因**：
  - DX12 `pb_core.ini` 在 `NativePaletteViews = 1` 下按槽位序号动态路由，但林德薇恩 `BodyC` 的半透明星空/蕾丝裙摆着色器 `ps-t5` 并非标准 `LightMap` 槽；同时 `pb_core.ini` `if $pb_is_color_pass == 0` 的 3 槽位兜底分支条件过宽（仅判 `ps-t2->width > 0`），易误覆非标准材质。
- **通用修复方案**：
  1. 在 [`CharacterProfileModels.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Models/CharacterProfileModels.cs) 的 `PartDrawRange` 新增数据驱动字段 `SkipPbSlots`（JSON: `skipPbSlots`），在 [`profiles/lindverne.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/lindverne.json) 为 `BodyC` 配置 `["LightMap"]`。
  2. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 跳过 `ctx.SkipPbSlots` 指定的语义槽位；在 [`CharacterProfileService.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/CharacterProfileService.cs) 的 `MergePartPreservingHistory` 保留已有 range 的 `SkipPbSlots`。
  3. 在 [`Dx12ModService.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Dx12ModService.cs) 收紧 `pb_core.ini` 3 槽位兜底分支条件，要求 `ps-t2` 为正方形 2D sRGB 颜色贴图（`width >= 64 && width == height && array == 1 && format in (99,72,78,29)`）。
  4. 补充回归单测 `V4_ExternalDeltaTime_AndBodyCSkipLightMap_LowerCleanly`。
- **适用边界**：所有角色中存在非标准 PBR 槽位布局的特殊半透明/特效子网格（数据驱动按 range 声明 `skipPbSlots` 即可）。

---

### KB-041：`CommandList\ZZMIv1\PrintText` 纯文本菜单缺失致 `$help == 1` 子热键盲操

- **实机症状**：
  - 挽昼 德蕾琪娜-HC / 林德薇恩-HC / 艾尔妲-HC 按 `Ctrl+Alt+1/2/3` 无菜单弹出，但绝大多数换装热键都带有 `condition = $active == 1 && $help == 1`，导致用户无法看到按键提示与开关状态。
- **取证与排查过程**：
  1. 源 INI 通过 `Resource\ZZMIv1\Text = ref ResourceHelpText`（`.buf` 纯文本）+ `Resource\ZZMIv1\TextParams`（NDC 坐标/前景色/背景色/边距）+ `run = CommandList\ZZMIv1\PrintText` 调用 DX11 ZZMI 专属文本打印库。
  2. DX12 端无此文本渲染库，原 V4 管线直接将其剪枝。
- **根本原因**：
  - V4 缺少对 `ZZMIv1/XXMI` `PrintText` 外部文本菜单的转译支持。
- **通用修复方案**：
  1. 新增 [`PrintTextOverlayPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PrintTextOverlayPass.cs)，离线解析 `.buf`/内联文本与 `TextParams`，使用 Win32 GDI32 抗锯齿渲染（纯白掩码混合避免 GDI32 Alpha 清零）生成 Top-Down `R8G8B8A8_UNORM` DDS 贴图，并合成 `[CustomShader_V4_PrintText_N]` 调用内置 `shaders\generic_draw_2d_dx12.hlsl` 绘制。
  2. 在 [`V4AssetPackager.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4AssetPackager.cs) 中将 `meg.SynthesizedTextureResources` 置于 `LiveResourceNames` 循环之前显式物化，避免被 `UnsupportedEffectPruner` 重建 `meg.Resources` 后的 `alreadyEmittedRes` 短路跳过。
  3. 补充回归单测 `V4_PrintTextOverlay_AndWengineFx_SynthesizesDdsAndMapsGlowMap`。
- **适用边界**：所有基于 `CommandList\ZZMIv1\PrintText` / `ZZMI\PrintText` / `XXMI\PrintText` 实现纯文本按键提示面板的 DX11 Mod。

---

### KB-042：纯 Skip 隐藏包热键失效（缺 `$pb_active = 1`）与抓帧合并顶占原语义部位名

- **实机症状**：
  - 蕾米埃尔「隐藏武器的翅膀」转换后默认生效，但按 `Alt+9` 无法开关（因 `[KeyRemielleWinglessToggle]` 挂了 `condition = $pb_active > 0`，但 5 个 `[TextureOverride_*_Skip_*]` 段未写 `$pb_active = 1`）。
  - 补抓蕾米埃尔战斗武器部件入库后，新 IB `726db024` 顶点数排前被自动命名为 `Hair`，把原有 `Hair`/`Wings`/`Face`/`EyeBrows` 全部顺延改名为 `Part4`/`Part5`/`Part6`/`Part11`。
- **根本原因**：
  1. `V4DrawEmitter` 发射纯 `[TextureOverride_*_Skip_*]` 段时遗漏了 `$pb_active = 1` 注入。
  2. `CharacterProfileService.MergeSkinPreservingHistory` 同版本合并时，允许新 IB 按自动分配的 `PartId`（如 `Hair`）抢占仍在 `updated` 中出现的旧 IB。
- **通用修复方案**：
  1. 在 [`V4DrawEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs) 的纯 Skip 段发射逻辑中按需补写 `$pb_active = 1`。
  2. 在 [`CharacterProfileService.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/CharacterProfileService.cs) 中禁止同版本新 IB 抢占老 IB，强制保留已有 IB 的策展语义部位名并将冲突新增 IB 顺延改名为 `PartN`，并补充回归单测 `MergeSkinPreservingHistory_PreservesCuratedPartIds_AndShiftsNewCollidingIbToPartN`。
- **适用边界**：所有纯部件隐藏包以及所有角色战斗/配件增量补抓入库场景。

---

### KB-043：DX11 外部时间插件变量 `$\Time\DeltaTime` 触发跨命名空间拦截

- **实机症状**：
  - 「部件-伊德海莉-七彩触手」在 V4 转换时被诊断拦截：`v3-unresolved-namespace-var`（`[Present]` 引用了未解析外部变量 `$\Time\DeltaTime`）。
- **根本原因**：
  - Mod 依赖 DX11 外部时间插件提供帧间时间差 `$\Time\DeltaTime` 驱动色相动画，在 DX12 下该跨命名空间变量恒为 0。
- **通用修复方案**：
  - 在 [`PrintTextOverlayPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PrintTextOverlayPass.cs) 新增 `LowerExternalDeltaTime`，自动将 `$\Time\DeltaTime` 替换为 `$pb_v4_dt`，并在 `[Constants]` 与首个 `[Present]` 顶部注入基于内置 `time` 的带钳位（`[0, 0.25]`）帧差计算；补充回归单测 `V4_ExternalDeltaTime_AndBodyCSkipLightMap_LowerCleanly`。
- **适用边界**：所有在 `[Present]`/`CommandList` 中引用 `$\Time\DeltaTime` 驱动彩虹变色或平滑动画的 DX11 Mod。

---

### KB-044：DX11 `vs-t0` 骨骼驱动物理 CS（鞋跟弹簧/铰链摆动）对接 DX12 PreSkin 原生调色板

- **实机症状**：
  - 知更鸟 `知更鸟.zip`（伊德海莉彩绘 + 穆勒鞋后跟精修 + 碧海星泪妆）在 V4 自动转换时，其物理弹簧着色器 `[CustomShaderMuleSpring]` 因写有 `cs-t1 = ref vs-t0` 被 `UnsupportedEffectPruner` 剪枝，导致下游 `[CustomShaderMulePose]` 与 `ResourceMulePosition` 断链、未能关联静态位置缓冲而被诊断拦截。
- **取证与排查过程**：
  1. 拆解 `MuleSpring.hlsl` 与 `MulePose.hlsl`：
     - `MuleSpring.hlsl` 从 DX11 `vs-t0`（每骨 3×`float4` 行主序）读取髋/脚/脚趾骨骼，解算左右脚独立弹簧角度并写入 96 字节跨帧持久状态缓冲 `ResourceMuleState`（`RWBuffer<float>`）；
     - `MulePose.hlsl` 读取 `ResourceMuleState` 与 `ShoeMask.buf`，对 40 字节基础位置缓冲执行后跟铰链旋转并写入 `ResourceMulePosition`，再交给蒙皮。
- **根本原因**：
  - DX11 下物理 CS 通过 `vs-t0` 借用游戏实时骨骼调色板；DX12 在 `NativePaletteViews = 1` 下没有 `vs-t0`，而是在 `CommandList_PreSkin_*` 阶段通过 `cs_preskin_palette_resource` 零拷贝暴露 64 字节列主序 `StructuredBuffer<Bone64>`（`Resource_Body_LivePalette`）。
- **移植与落地方案**：
  1. 将 `MuleSpring.hlsl` 改写为 SM6 版本，直接绑定 `StructuredBuffer<Bone64> Bones : register(t1)` 并按列转行还原 `float3x4`（与 `generic_dx12_palette_to_dx11_bones48.hlsl` 等价），免除中间拷贝；
  2. 将 `MulePose.hlsl` 改写为 40 字节 `StructuredBuffer<Vertex>` → `RWStructuredBuffer<Vertex>`，输出缓冲 `ResourceMulePosition` 标记 `compute_scope = command_list` + `compute_full_write = 1`，而跨帧弹簧状态缓冲 `ResourceMuleState` 保持持久（不加 `compute_scope`）；
  3. 使用 `DxcCompilerInterop.CompileToSm6` 预编译为零售签名 `.cso`（`mule_spring_dx12.cso`、`mule_pose_dx12.cso`），挂载在 `[CommandList_PreSkin_Body]` 的 `generic_lbs_skin_dx12.cso` 之前，并将 `[CustomShader_Body_Skin]` 的 `cs-t0` 指向 `ResourceMulePosition`；实机跑跳抬脚验证后跟弹簧物理完全正常、零诊断错误。
- **适用边界**：所有在 DX11 `DRAW_TYPE == 1` 阶段通过 `vs-t0` 骨骼调色板驱动自定义弹簧/铰链/布料顶点预变形 CS 的高阶物理 Mod。

---

### KB-045：仪玄默认皮肤缺失 DX11 贴图哈希与静态葫芦内胆（`ceb9021f`）残留

- **实机症状**：
  - 将 GameBanana `Yixuan Divine Bird` 的 3 个拆分包（主体包 `simple_toggle`、独立头发包 `hair`、`skiphulu.zip`）独立转换并启用后，预检提示 `Body`/`Hair` 未命中主贴图且 `HULU1(0fdae851)`/`HULU2(0219df6e)` 未命中；实机切回默认皮肤后，葫芦外壳已被 `skiphulu`（`Part5 / 99746d2a`）隐藏，但后腰正中仍残留一块黑色半椭圆形网格（葫芦内部墨水液面/内胆）。
- **取证与排查过程**：
  1. 核查 [`profiles/yixuan.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/yixuan.json) 默认皮肤：`Body`、`Hair`、`Part3` 的 `knownDx11TextureHashes` 均为 `null`，导致 DBMT/Catter 生成的 Hash 贴图覆写段（`Yixuan_Texture.ini` / `YixuanHair_Texture.ini`）无法自动绑定到 `ps-t3/t5/t6`。
  2. 实机在仪玄默认皮肤角色界面执行 `pbmm skin-probe`，核对全帧 9 个 PreSkin 均已收录，紧跟葫芦 `Part5 (99746d2a)` 之后存在一个 24 顶点 / 66 索引的非 PreSkin 静态网格 `IB = ceb9021f`（`PS = ceba6b7808ceb3b8`）；热重载跳过 `ceb9021f` 后后腰黑块立刻消失。
- **根本原因**：
  - 仪玄默认皮肤指纹缺失 `Body`/`Hair`/`Part3` 的历史 DX11 贴图哈希，且漏收无 PreSkin 的静态子部件 `HuluInner`（`ceb9021f`）。
- **通用修复方案**：
  1. 在 [`profiles/yixuan.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/yixuan.json) 默认皮肤补全 `Body`（`2a4f37a6`/`d7db2bc6` 等）、`Hair`（`7e38b38b`/`84fe943d` 等）、`Part3`（`e6dca725`/`1fcedcc3` 等）的 `knownDx11TextureHashes`。
  2. 新增静态部件 `HuluInner`（`dx12IbHash: "ceb9021f"`, `0+66`, `preSkin: null`, `knownDx11Hashes: ["0fdae851", "0219df6e"]`）。重新转换 3 个独立包后全部 0 错误 / 0 警告且后腰零残留。
- **适用边界**：所有针对仪玄默认皮肤使用 DBMT Hash 贴图替换或隐藏腰间葫芦的 DX11 Mod。

---

### KB-046：原始 `ps-tN` 槽位保存/恢复误晋升为 `Resource\PB\Diffuse` 致 `ps == 2` 描边变鲜红

- **实机症状**：
  - `Eldreda Sunbringer Night Vine full ver 4.2.zip` 转换后，在**角色界面和战斗界面**中，3 个头发差分里有 2 个（Mod 新发型 `$v117 == 0/1`）在前发与刘海边缘出现一圈刺眼**鲜红色轮廓线**；第 3 个原版发型（`$v117 == 2`）正常，且大世界场景全部正常。
- **取证与排查过程**：
  1. 对照源 `a.ini` 的 `e12e13f8`（艾尔妲 `Legs` = 长发）绘制流程：`$v117 == 0/1` 会先调用 `CommandList231A` 将原始 `ps-t2..ps-t7` 备份到 `Resource231T2..T7`，调用 `CommandList022` 清空 GlowMap 后再原样恢复 `ps-t2..ps-t7 = ref Resource231T2..T7`，随后绘制前发 `CommandList057`。
  2. 检查转换后 `port_v2.ini` 的 `[CommandList231A]`：`ps-t3 = ref Resource231T3` 被误降低为 `Resource\PB\Diffuse = ref Resource231T3`，且在 `CommandList057` 前触发了 `run = CommandList\PB\SetTextures`。
- **根本原因**：
  - 在角色界面和战斗界面的描边 Pass（`ps == 2` / `6ca74992200d35ca`）中，`ps-t2` 才是头发 Diffuse，而 `ps-t3` 绑定的是原版头发的 **LightMap（红通道高亮）**。
  - `DrawLoweringPass.EmitDirectPsSlotBinding` 未识别「从 `ps-tN` 捕获又恢复回同一 `ps-tN`」的原始槽位备份，将其晋升为语义槽 `Resource\PB\Diffuse`；随后 `pb_core.ini` 的 `if ps == 2` 分支（KB-011）把 `Resource\PB\Diffuse` 写入 `ps-t2`，等价于把原版 `ps-t3` LightMap 串槽塞进了描边 Diffuse，渲染出鲜红描边。
- **通用修复方案**：
  1. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 新增 `BuildSavedRawPsSlotResources`，自动识别所有通过 `ResourceX = ref ps-tN`（`N ∈ 0..15`）捕获的原始槽位备份。
  2. 在 `EmitDirectPsSlotBinding` 中，当写回目标槽位与捕获来源槽位一致（`savedSlot == slotNum`）时，直接发射 `ps-tN = ref ResourceX`，禁止晋升为 `Resource\PB\*` 语义槽。
  3. 在 [`V4Phase5StaticSlotTruthTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase5StaticSlotTruthTests.cs) 新增回归单测 `V4_SavedRawPsSlotRestore_DoesNotPromoteToPbDiffuse`。
- **适用边界**：所有在辅助 `CommandList` 中暂存并恢复原始 `ps-t0..15` 槽位的复杂 DX11 Mod（同时避免 `ps-t7` MatCap 阵列恢复被误路由到 `Resource\PB\GlowMap`）。

---

### KB-047：IB 段无绘制 `ResourceX = copy vb0` 跨部件生产者漏生成 PreSkin 致上身爆模拉丝

- **实机症状**：
  - 星见雅 `daisymeow_miyabi_elegant_gown_-_simple_toggle_bc85d.zip` 转换后零诊断错误，但进游戏后**上身/胸口拉丝爆模成大片尖锐三角面**，而头发、脸部妆容、裙摆下身与武器均完全正常。
- **取证与排查过程**：
  1. 检查源 `Miyabi/Miyabi.ini`：`[TextureOverrideMiyabiBodyA]`（`981c1a1e`，对应星见雅指纹 `Hair` / `41ce04eb`）将所有 `drawindexed` 注释掉，仅执行 `ResourceBodyVB = copy vb0`；随后下身 `[TextureOverrideMiyabiLegsA]`（`d8003df3`，对应 `Body` / `73147da4`）在画完下身后于中段切入 `ib = ResourceMiyabiBodyAIB` + `vb0 = ResourceBodyVB` + `vb1 = ResourceMiyabiBodyTexcoord` 绘制上身。
  2. 检查转换产物 `port_v2.ini`：`[TextureOverride_PreSkin_Hair]` 完全缺失，且 `[TextureOverride_Body_BodyA_2Draw]` 中段未切换 `vb0`，导致上身索引错读下身 `Resource_Body_SkinnedOut` 顶点。
- **根本原因**：
  - `Dx11ProfileMatcher.RedirectPureSo0BorrowedDrawsToProducerPart` 仅从 `vg.So0AliasResources`（VB 段内的 `ref so0`）收集生产者别名，未扫描 IB 段（含因无 `drawindexed` 被降为 `IsNullIb` 的生产者段）内的 `ResourceX = copy|ref vb0|so0`，导致 `so0ProducerByAlias` 为空而提前返回，未触发混合段拆分与 skip-only PreSkin 生产者挂载。
- **通用修复方案**：
  1. 在 [`Dx11ProfileMatcher.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ProfileMatcher.cs) 的 `RedirectPureSo0BorrowedDrawsToProducerPart` 中补充扫描 `curMatches` 所有匹配 IB 段（含 `IsNullIb` 生产者）的 `ResourceX = copy|ref vb0|so0` 别名并关联其 `VbGroup`。
  2. 在 [`V4Phase5StaticSlotTruthTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase5StaticSlotTruthTests.cs) 新增回归单测 `V4_IbSectionCopyVb0Producer_EmitsPreSkinAndCrossPartBorrow`。
- **适用边界**：所有通过 IB 段 `copy vb0` / `ref vb0`（而非 VB 段 `ref so0`）将蒙皮后顶点跨部件借用给另一着色器 Pass 绘制的 DX11 Mod。

---

### KB-048：Mod 自建 `namespace = ZZMI\*` 段落被 `PreSkinPlanAssemblyPass` 误过滤致未定义调用报错

- **实机症状**：
  - `sunbringerdracaenechristmas_gb_base.7z`（德蕾琪娜圣诞）预检通过（7/7 网格），但转换校验报错：`段 [TextureOverride_Hair_HairA_5Draw] 调用了未定义的段落 [CommandList_ns_ZZMI_SheerStockings_DracXmas_Apply / Clear]`。
- **根本原因**：
  - 源 Mod 子 INI 使用了 `namespace = ZZMI\SheerStockings`，扁平化后段落名变为 `CommandList_ns_ZZMI_SheerStockings_*`；`DrawLoweringPass` 认为该段在 `meg.Documents` 中已定义并保留了 `run =` 调用，但 `PreSkinPlanAssemblyPass.BuildUnifiedReachabilityClosure` 用 `!sec.Name.Contains("ZZMI")` 试图跳过外部内置库时将其一并过滤，导致输出 INI 缺失定义段。
- **通用修复方案**：
  1. 在 [`PreSkinPlanAssemblyPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinPlanAssemblyPass.cs) 将过滤条件收窄为 `!sec.Name.Contains(@"\ZZMI", StringComparison.OrdinalIgnoreCase)`（仅跳过真正的外部 `\ZZMI\` 路径，保留扁平化后的 `CommandList_ns_ZZMI_*`）。
  2. 在 [`V4Phase5StaticSlotTruthTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase5StaticSlotTruthTests.cs) 新增回归单测 `V4_ModDefinedNamespacedZzmiCommandList_IsPreservedInReachabilityClosure`。
- **适用边界**：所有在自建子 INI 中声明 `namespace = ZZMI\...`（如 `ZZMI\SheerStockings` 等）的 DX11 Mod。

---

### KB-049：Fexsc 顶点姿态采样物理 CS（`Motion.hlsl`）DX12 零拷贝移植范式 & 爱芮双形态指纹补全

- **实机症状**：
  1. `cowdreda_elkini_final_by_fexsc.zip`（艾尔妲奶牛比基尼）携带 Fexsc 软体/尾巴/牛耳/丝带/牛铃物理着色器 `Motion.hlsl`（在 Draw 阶段通过 `ResourcePoseSample = copy vb0->Region(0, 640)` 采前 16 个已蒙皮顶点，原地写回 `ResourceMotionWork` 供下一帧蒙皮）；V4 剪枝该物理 CS 后 `Body` 位置流断链被拦截。
  2. `Aria皮肤上有黑圈.zip`（爱芮）转换后皮肤出现原版机械关节暗斑黑圈，且角色默认皮肤与「不和谐音」皮肤存在未收录的第二形态。
- **移植与修复方案**：
  1. **Fexsc `Motion.hlsl` 通用移植范式**（与 KB-044 `vs-t0` 骨骼驱动物理并列）：
     - 将 `Motion.hlsl` 中的 typed `Buffer<float>` / `RWBuffer<float>` / `Buffer<float4>` 替换为 `StructuredBuffer<SkinnedVert>` / `RWStructuredBuffer<SkinnedVert>` / `StructuredBuffer<float3>` / `StructuredBuffer<float4>`（原 340 行物理求解代码零改动），经 `DxcCompilerInterop.CompileToSm6` 预编译为零售签名 `shaders\motion_dx12.cso`；
     - 将 `[Resource_Body_Position]` 设为持久 `RWStructuredBuffer`（`stride = 40`，不加 `compute_scope = command_list`），在 `[CommandList_PreSkin_Body]` 的 `run = CustomShader_Body_Skin` 之后直接紧跟 `run = CustomShaderMotion`，以 `cs-t0 = Resource_Body_SkinnedOut` 零拷贝读取当前帧蒙皮姿态并写回 `cs-u0 = Resource_Body_Position`（`cs-u1 = ResourceMotionState` 保持持久），免除 `copy vb0->Region`；实机验证软体抖动、尾巴/牛耳/丝带/牛铃与全部 38 张贴图及切换键完全正常。
  2. **爱芮指纹补全**（[`profiles/aria.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/aria.json)）：
     - 补齐默认皮肤 `Body`/`Hair` 的 4 个 DX11 `LightMap` 哈希（`ab389fa7`/`f575fc9d`、`34c4faaa`/`34583b2b`）与 2 个 `MaterialMap` 哈希，皮肤黑圈彻底消失；
     - 同皮肤多形态按「同一 `skin` 内追加 `Form2*` 独立 `partId`」原则收录：`default`（双形态 12 部件）、`萌力加载中`（6 部件，形态 2 与默认皮肤共用）、`不和谐音`（双形态 11 部件，含独有 1-bone 配件 `Form2Extra / 24d64b25`）。
- **适用边界**：所有 Fexsc 系列 `copy vb0->Region` 物理抖动 Mod，以及绝区零中单皮肤多形态角色的指纹建档。

---

## 常见误报 / 原生预期行为（非转换器 Bug）

排查新 Mod 时先排除以下已知的 DX11 原生行为或预期降级，避免重复查错：

1. **免费基础版（`base ver`）或精简包帮助图/README 与实际 INI 键位不一致（如 `ye_shunguang_crimson_moon_white_plume_base_ver_34` 的 `k` 键、`Belle_C2-yyzj- 3.0FixA` 的 `Shift + ↑`、`伊德海莉-Yidhari devil sister v1.01` 的裸腿键）**：
   - **原因**：作者复用旧版/完整版帮助图或 `readme.txt`，但源 DX11 INI 实际未打包对应模块或改了绑键（如 `0Yidhari.ini` 实际将裸腿 `[Keyleg]` 绑为 `key = f` 而非帮助图所示左箭头），属于源 Mod 差异，非 DX12 转换器遗漏。
2. **DX11 `ShaderFixes\help.ini` 纯文本按键帮助窗热键无画面（如 `叶瞬光-小龙女.7z` 的 `Ctrl+Alt`）**：
   - **原因**：源 INI 中 `[KeyHelp]` 仅切换 `$help` 以调用 `pre Resource\ShaderFixes\help.ini\Help = ref ResourceHelp`（依赖 3DMigoto/XXMI DX11 专属 Geometry-Shader 文本渲染器 `help.ini`），不控制任何模型部件；DX12 运行时无此插件，转换器按 `SafeDegraded` 策略安全降级剥离，其余实际换装热键均正常工作。
2. **Modding Studio 调色滑块色条与模型实际颜色对不上（如 Hue 84% 滑块显品红、毛衣变绿）**：
   - **原因**：`menu.hlsl` 固定用 `ciWheel(amount)` 绘制彩虹色条，但 `recolor.hlsl` 默认 **Mode 0（Shift / 相对色相偏移）** 按 `hue = frac(hue / 6 + (a.y * 2 - 1) * 0.5)` 计算——即 `Hue = 50%` 为原色不偏移、`84%` 是在原贴图底色上顺时针旋转 `+122°`（红底旋 +122° 正好变绿），DX11 下行为完全一致。
   - **验证方式**：在菜单卡片内点模式切换按钮切到 **Mode 1（Tint / 绝对染色）** 或 **Mode 2（Duotone）**，此时直接按 `wheel(Hue)` 绝对取色，成色与滑块条完全一致。
3. **Modding Studio `Skin Gloss`（`skin_gloss.hlsl` 油光/水光）滑块无效果**：
   - **原因**：该效果是绑定到游戏 3D 网格绘制上的附加 PixelShader（`blend = ADD ONE ONE`, `depth_func = equal`），依赖 DX11 引擎 VS 插值与常量缓冲寄存器布局；Converter V4 按预期由 `UnsupportedEffectPruner` 安全剥离为 `PrunedGameCbCoupled`（避免在 DX12 PSO 签名不匹配时黑屏或崩溃）。同页的 **Skin Tone（肤色深浅/饱和/暖度/底色/亮度）** 走 Compute 烘焙，在 DX12 下完全可用。

---

## 实机排障标准 SOP（速查清单）

遇到新的实机异常时，按以下 4 步快速定界（通常 3–5 分钟内定位根因）：

1. **先分大类**：
   - **爆面 / 飞点 / 骨架撕裂**：优先查 `PreSkin` VB/Stride/格式、多部件拼装骨骼映射、IB 索引偏移或 `VertexLimitRaise` 匹配。
   - **整体贴图错位 / 腿部肤色错**：查 `port_v2.ini` 中该部位 `Draw` 段的 `Resource\PB\*` 绑定与 `SetTextures` 调用位置（参考 **KB-001** / **KB-003**）。
   - **局部白线 / 光影高光发反 / 金属度塑料感**：优先怀疑 `LightMap` / `MaterialMap` / `NormalMap` 通道互反或 DXGI 格式异常（参考 **KB-002**），直接对原始 `.dds` 采样 R/G/B 分布验证。
   - **2D 菜单/滑块缺失或按键无响应**：查 `[Present]`、`[Key*]`、`Draw_2D.hlsl` 是否被 `UnsupportedEffectPruner` 剪枝或 SM6 预编译失败（参考 **KB-004**）。
   - **角色切换串模 / 残影**：查 `$pb_skin_active` 守卫与跨帧状态重置。
2. **先看诊断，再看产物**：
   - 运行 `pbmm convert run "<zip>" --converter v4 --json` 检查 `diagnostics` / `warnings`；
   - 直接阅读生成包内 `port_v2.ini` 对应部位的 `PreSkin` 与 `Draw` 段，核对与源 DX11 INI 的指令语义差异。
3. **验证前不动运行时**：
   - 优先确认是否为转换器/源 Mod 问题（90% 以上属此类），确认属于 `d3d12.dll` 渲染层问题再启用命名管道实机取证。
4. **沉淀闭环**：
   - 任何新修缺陷必须补齐：① 通用 Pass 修复（零硬编码）→ ② 内存合成单测 → ③ 20-Mod Golden Gate 零退化验证 → ④ 在本文档新增 `KB-00N` 条目。

---

## 新增条目模板（后续批次测试直接复用）

```markdown
### KB-00X：<一句话概括缺陷模式>

- **实机症状**：
  - <角色/Mod 名称 + 截图可见现象>
- **取证与排查过程**：
  1. <查看 port_v2.ini / 源 INI / DDS / 抓帧的具体证据>
- **根本原因**：
  - <抽象到渲染管线 / INI 语义 / 资产格式的本质原因>
- **通用修复方案**（Commit `<hash>`）：
  - <涉及文件、核心算法与回归单测>
- **适用边界**：<覆盖哪类 DX11 Mod，已知不适用场景>
```
