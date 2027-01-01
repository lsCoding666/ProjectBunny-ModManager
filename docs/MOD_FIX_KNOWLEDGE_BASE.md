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
| **KB-050** | 混合 `so0` 跨部件借用角色上半身建模炸裂、下半身不生效 | 生产者源 IB 段为无 `drawindexed` 的纯 `handling = skip` 占位段，`Dx11ProfileMatcher` 误将其计入 `HasOwnMeshDraw` 且优先 `InlineVb1Texcoord` 错配；`IrVerificationPass` 未跳过 `BorrowedSo0ScopeOp` 触发假越界 | 已根治 | `奥菲斯魅魔-建模炸裂.zip` |
| **KB-051** | 角色可调配件（头发/翅膀/尾巴/肩甲）或 DBMT 新格式注释导出 Mod 贴图退回原版 | 共享图集各部位指纹仅单部位收录 DX11 贴图哈希未跨等价类传播；DBMT `; <ibHash>_<idx>_<texHash>_Hash_<Slot>` 注释格式未纳入解析兜底 | 已根治 | `狩野樱Evelyn-贴图错误.zip`、`Alice -yyzj- V1贴图错误.rar`、`Alice_泳装皮 贴图错误.rar` |
| **KB-052** | 半透明薄纱（`BodyC`）角色界面半透明正常，但大世界先后出现洋红/原版黑红蕾丝/不透明暗蓝纱 | `BodyC` 特殊半透明着色器在大世界使用独立主色（`1c472eb14974c127`/`76cdc9a0f188b4e0`）与描边（`fbbfc85f9f7cf461`）PS；缺失 `filter_index = 1/2` 契约导致 `if ps != 2 && ps != 4` 放行 `cull = none` 在描边 Pass 铺满正面，且 `skipPbSlots: ["LightMap"]` 需经 `$\PB\skip_lightmap` 透传到 `pb_core.ini` | 已根治 | `林德薇恩-夏日泳装.rar`（`BodyC`） |
| **KB-053** | 跨部件 `copy vb0` 借用且同时启用 RabbitFX 的角色（如星见雅）补齐 PreSkin 后上身胸口依然撕裂爆模 | `BorrowedSo0ScopeOp` 借用子段继续走 `CommandList\PB\RFXDraw`（`scope = caller` 的 `RFXCutoutDepth/Color`），`d3d12.dll` 不捕获父段中段重绑的 `vb0 = Resource_*_SkinnedOut`，导致借用索引错读宿主顶点 | 已根治 | `daisymeow_miyabi_elegant_gown_-_simple_toggle_bc85d.zip` |
| **KB-054** | 大世界水晶高跟鞋/半透明薄纱配件边缘出现严重纵向 TAA/DLSS 拖影虚影 | 3D caller-PSO `[CustomShader*]` 裸写 `blend = ADD BLEND_FACTOR INV_BLEND_FACTOR` 广播到全部 MRT（含延迟管线 `o1/o2/o3` 法线/材质/运动矢量），且从 RabbitFX 宿主调用时被误路由进 `CommandList\PB\RFXDraw` 覆盖自身混合状态 | 已根治 | `daisymeow_astra_wedding_dress_simple_toggle.zip`（`CustomShaderHeels`/`CustomShaderBra`） |
| **KB-055** | LLMenuEXT 身材调整滑块（`RESIZE SLIDERS`）拖动无任何效果 | `PrecompileCallerBoundCopyBackMorphShaders` 仅预编译 `LLMEXT_RESIZE_SKIN.hlsl` 未接通输出：`cs-u5 = copy` 无 UAV 权限、`t52..t54` 未升为 `StructuredBuffer`、`CustomShader_Body/Part4_Skin` 仍读静态原文件且 `ByteAddressBuffer` 与 `R32_FLOAT` `RWBuffer` 不兼容 | 已根治 | `[LL] Remielle Ultimate Alpha - LEWDHAND Ver.zip` |
| **KB-056** | DaisyMeow 等 `Simple Toggle` 免费精简版在 DX11 (ZZMI) 正常显示黑丝/上衣/配饰，转 DX12 后消失 | 源包删掉了 `[Constants]` 声明与 `[KeySwap*]` 但保留 `if $swapkeyN == 1`；DX11 ZZMI 对未声明变量 `if` 解析失败直接丢弃该行令块内 `drawindexed` 无条件执行，而 V4 将未声明变量合成 `global $swapkeyN = 0` 反而把这些部位恒定隐藏 | 已根治 | `daisymeow_yixuan_divine_bird_-_simple_toggle_61b8a.zip`（仪玄黑丝）、耀嘉音 `606260` |
| **KB-057** | 角色武器/棺材、腰饰、眼镜等原版可切换隐藏部件进游戏后永久消失 | 带 `match_first_index` 的条件隐藏段（`if $W == 1 / handling = skip`）在 `V4SemanticAnalyzer` 误入 `ibDraws` 并被判为 `SkipOnlyRangeDraw`，`DrawLoweringPass`（`Draw3D`）剥离 `handling` 且 `V4DrawEmitter` 硬编码输出无条件 `handling = skip` | 已根治 | `Roxy -yyzj-.7z`（洛克茜 `W1..W5` 棺材 / `yaobu` / `yanjing`） |
| **KB-058** | LLMenu 系列套装预设键、随机换装键、一键重置与槽位存取键（含对应 2D 菜单按钮）全部失效，但发色与单件键正常 | `Dx11ModFrontend.CollectUnsupportedPresentCommandLists` 只要 `CommandList*` 含 `ShaderFixes\help.ini` 弹窗提示便整段连坐剥离，并级联误删调用它的换装 `CommandList*` 与 17 个 `[Key*]` | 已根治 | `[LL] Remielle Ultimate Alpha - LEWDHAND Ver.zip`（17 个 `[Key*]` + 51 个 `CommandList*`） |
| **KB-059** | 角色 2D UI 主题贴图包被错转为 3D 皮肤 Mod，2D UI 图错贴到角色头发上且所有 UI 替换丢失 | UI 包内含隐藏原版 UI 元素的 `handling = skip` 段，`V4UiTexturePackageConverter` 一刀切拒绝 `handling` 致回落 3D 管线，并将 `run = CommandListSkinTexture` 探针后的 2D UI 贴图误挂为 3D 头发贴图 | 已根治 | `Jane.zip`（简 2D UI 主题包） |
| **KB-060** | V4 转换成功但导入失败，报「安装包缺少 `port_v2.ini` 引用的文件或目录：`PortMeshes\*.assets`」 | 源 Mod 网格缓冲使用混淆扩展名 `.assets`，`V4AssetPackager` 正常打入 ZIP，但 `Dx12ModService.AllowedAssetExtensions` 白名单未收录 `.assets` 导致导入预检将其滤除 | 已根治 | `可爱毛衣.7z`（照 `Zhao-Lunette By ShaoJiang`） |
| **KB-061** | 切换角色后角色界面画面冻结、大世界 3D 画面黑屏仅剩 2D UI | 角色挂件小屏幕（如千夏拓麻歌子 `Part8`，`7070e9fb`）复用引擎标准 4 顶点 6 索引单位 Quad IB（`firstIndex=0, indexCount=6`），纯贴图/隐藏段对其发射 `handling = skip` 误杀全游戏全屏后处理与大世界合成 Pass | 已根治 | `qianxia.zip`（千夏 `SunnaScreen` / `Part8`） |
| **KB-062** | 铃默认皮肤 Mod 下半身整截消失、头发一半原版一半新发，或左耳环残留未隐藏 | `profiles/belle.json` 默认皮肤将 `Hair`（`36513718`, 35 骨骼）与 `Legs`（`91dbea7b`, 27 骨骼）的 DX11/DX12 哈希串号混叠，且缺 `Earrings`（`67f7fd9d`）与 `FaceShadow`（`311d98bd`）部位指纹 | 已根治 | `kagamine_rin_belle_a2ddf.zip`、`levi_belle_sensualbunny.zip` |
| **KB-063** | 角色头以下身体/服饰全部消失（转换包无 `PortMeshes/`、全段退化为无条件 `handling = skip`） | 源 INI 的 `CommandList` 段名含空格（如 `CommandList_IB_Yi Xuan_C1_身体_Component1`），`NamespaceResolver` 扁平化与 `HasTransitiveDrawCall` / `RunLineExpandRegex` / `PortIniValidator` 的 `[^\s;]+` 正则在空格处截断，导致 `V4SemanticAnalyzer` 误判 IB 段无绘制并转为 `IsNullIb` | 已根治 | `Yi Xuan_C1-yyzj-V2.rar`（仪玄 `墨形影踪`） |
| **KB-064** | 双皮肤共享同网格（如爱芮原皮+不和谐音机器人）的 `LightMap` 漏绑导致胸口/腰腹/大腿残留原版灰暗脏斑 | `aria.json` 两套皮肤 `Form2Body` 缺 `ps-t5` DX11 哈希，且 `Dx11ProfileMatcher` 未跨同角色同 `Dx12IbHash` 兄弟皮肤池化严格条件 `this =` 覆写、并在多条件体时直接 `continue` 丢弃 | 已根治 | `Aria_Robot皮肤上有黑圈.zip`（爱芮 `默认皮肤` + `不和谐音` 形态 2） |
| **KB-065** | 源 INI 删减子网格后残留起点越界死 `drawindexed`（`start >= ibCount`），V4 报 `IR_DRAWINDEXED_OUT_OF_BOUNDS` 硬阻断 | `DrawLoweringPass` 未剪枝单 IB 起点即越界的死绘制（DX11 硬件静默忽略），且 `IrVerificationPass` 清空上游告警 | 已根治 | `某樱-伯尼丝.zip`（柏妮思 `Burnice Cowgirl v1.0`） |
| **KB-066** | 多变体 `Texcoord` 源包缺失个别 `.buf` 文件，转换报未定义资源 `Resource_*Texcoord*` 阻断 | `PreSkinPlanAssemblyPass` 跳过缺失 `.buf` 变体未加入 `tcRename`，但文本重写 `TexcoordBlock` 时原样残留悬空 `vb1` 引用 | 已根治 | `某樱-星见雅.zip`（`MiyabiHairMod.ini` 缺 `.buf`） |
| **KB-067** | 混合 `[Present]` 块泄漏 Compute Shader 报 `DX12 Present 不支持 Compute Dispatch`，以及 `$\KatFXMatcap\*` / `$\CustomPhysicsLib\*` 未解析变量阻断 | `PresentAndControlFlowPass` 未将带非 `null` `cs =` 的 `CustomShader` 纳入 compute 集合且未递归拆分混合 `if` 块（并需排除 2D 菜单 `cs = null`）；`ExternalLibraryAdapter` 未登记上述插件与多级反斜杠路径 | 已根治 | `艾尔妲_(韩).zip`（`Eldreda Formal Dress`） |
| **KB-068** | 含中文资产文件名的 `.zip` 预检命中网格但转换报未生成 PreSkin / 替换 IB（`isV3PreSkin: false`） | 中文 Windows 打包的 `.zip` 采用 GBK (CP936) 且未置 `0x800` UTF-8 标志，.NET 8 `ZipFile.OpenRead` 默认 UTF-8 解码成 `\uFFFD` 致全部 `.buf`/`.ib` 无法解析 | 已根治 | `某樱-叶瞬光.zip`（叶瞬光 `镇海旗袍 v1.1`） |
| **KB-069** | 多 INI 组合包切换独立发型刘海后，额头仍残留原版齐刘海阴影（`FaceShadow` 未隐藏） | `V4DrawEmitter` 逐条发射 `IsSkipOnly` 隐藏段并按 `drawHash:firstIndex:indexCount` 去重，静默丢弃了第二个子 INI 对同一部位的条件 `handling = skip`；且 `Dx11ProfileMatcher` 未对 `IsSkipOnly` 回退匹配 `KnownDx11VbHashes` | 已根治 | `某樱-星见雅.zip`（`Miyabi.ini` + `MiyabiHairMod.ini`） |
| **KB-070** | 2D 调色盘菜单拖动滑块后服装/头发/武器全部变黑或无反应 | ① 延迟移入 `[CommandList_PreSkin_*]` 的 Compute 烘焙早于 3D Draw 运行，缺少子 INI `$*_active = 1` 置位；② `V4DrawEmitter` 未对省略 `cs-t120 = IniParams` 的烘焙段在 `dispatch` 前补齐；③ `V4AssetPackager` 将 `[Present]` 2D Compute 烘焙以裸 `.hlsl` 打包未预编译零售签名 SM6 `.cso` | 已根治 | `艾尔妲_(韩).zip`（服装/头发/武器调色盘） |
| **KB-071** | 纯贴图范围覆写段调用含条件 `drawindexed` 的辅助段（如 `FxBodyRedraw`）时，V4 误判已有主绘制并触发 `v3-skip-missing-draw`；`[Present]` 非混合 `if` 块未中和外部插件变量 | `GeometryMergePass` 仅用 `hasTransitiveDraw` 排除 `PureTextureRangeDraw`，`DrawLoweringPass` 也仅用传递检查跳过补发主 `drawindexed`；`PresentAndControlFlowPass.FilterPresentStmt` 未对非混合 `if` 条件与赋值右值调用 `NeutralizeStrippedExternalVarsInExpression` | 已根治 | `8d25fb`（艾尔妲 `Formal Dress Ver 1.42 4K`） |
| **KB-072** | 丝袜上叠加纹身/祥云半透明层出现肉色矩形底边或整条腿实心发红（未按透明遮罩镂空） | 宿主段挂载了 RabbitFX `FXMap` 镂空遮罩，同时用 `BLEND_FACTOR` `[CustomShader*]` 绘制外偏半透明纹身片面；因 KB-054 对 `CustomShader*` 禁用 `RFXDraw` 路由以保留混合状态，导致跳过 `RFXCutoutDepth` 深度预通、透明底像素未被裁掉 | 已根治 | `某樱-叶瞬光.zip`（叶瞬光 `镇海旗袍 v1.1` 常态/大招丝袜纹身） |
| **KB-073** | 跨部件 `so0` 静态合并角色进游戏后整条腿/半透明衣片完全消失（鞋子悬空） | `GeometryMergePass.TryPlanCrossPartSo0Merge` 仅扫描宿主段内直接 `IniDrawStmt` 并重建压缩 `MergedIndex`，未处理 `IniRunStmt` 调用的 `[CustomShader*]` 内 `drawindexed`（如 92352 索引腿部），导致辅助段绘制起点越界失效 | 已根治 | `26820c`（星见雅 `111Miyabi_v1.0.rar`） |
| **KB-074** | 角色脸部被黑/灰/紫杂乱贴图（如雨伞/武器贴图）覆盖错乱，而眼睛与头发正常 | 源 INI 连续堆叠多个 `CommandListSkinTexture` 触发段（`FaceIB` + 未登记伞 IB `S1/S2/S3IB`），紧随其后的未登记 `this = ResourceS` 被位置回退误挂到 `Face` 覆写脸部漫反射；且 `vivian-banshee.json` 缺旧版脸部漫反射哈希 `7b262ab6`/`66b5da8e` | 已根治 | `bc0a03`（`薇薇安-吸血鬼-发光1.rar`）、`1615c2`（`某樱-薇薇安.zip`） |
| **KB-075** | 知更鸟武器 Mod 转换时被跳过（`TextureOverrideRobinWeaponA(8341f01e)` 未命中），进游戏仍显示原版武器 | `profiles/robin.json` 默认皮肤已收录 `手杖`（`5a206ef9`，10758 索引）但 `knownDx11Hashes` / `knownDx11VbHashes` 为 `null` | 已根治 | `f5793f`（知更鸟 `Robin - Santa Girl`） |
| **KB-076** | 艾尔妲旗帜等 `GameCbCoupled` 自定义 PS 剥离连带丢失静态图案（STIGMATA/AUGUSTA/FAN ART），或展示界面正常但大世界/战斗图案失效 | `UnsupportedEffectPruner` 整段删除 `GameCbCoupled` PS 未抢救静态 `ps-t*` 替换；`eldreda.json` 需用 `pureTextureFilterIndex: 91` 隔离星层 PS（展示 `43dc43d74fb09647` + 大世界/战斗 `6032a03abac0d034`）并用 `scope = caller` 重放 | 已根治 | `艾尔妲_(韩).zip`（`a2a95c` / `8d25fb`） |
| **KB-077** | 次级部位（如双角/配饰）仅换 IB 剔除原版三角面，进游戏后左肩/胸口炸出碎裂灰色多边形且原版双角消失 | `Dx11ProfileMatcher.ResolveVbGroup` Step 4 兜底（同 INI 仅 1 个 VB 组）未核验归属，将属于 `Body` 的唯一 VB 错绑给仅换 IB 的 `Part3` | 已根治 | `f1966f`（`lindverne_christmas_dress_v10_726c1.zip`） |
| **KB-078** | 铃旧版 Mod 预检报错「`Part7` 有 60183/82744 顶点主权重超出 1 根骨骼上限（最大骨骼 66）」并整段跳过 | `profiles/belle.json` 在 `caf82ca` 回填时误将 1.x 合并 IB 哈希 `bea4a483`（82,744 顶点 / `max_bone=66`）写入 1-bone `Part7`（默认皮）与 `Part5`（夏日晴空） | 指纹污染已清除（1.x 旧合并包另属边界外） | `efb0f2`（`daisymeow_belle_bunny_pajama_simple_toggle.zip`） |
| **KB-079** | 依赖 ZZMI `Character` + `MergedSkeleton` + `Game\UsePalette` + 自定义双四元数 `RWBuffer<float>` 蒙皮链的 Mod 无法转换；初步接入后双臂/头发僵直闪烁且胸口残留原版紫色核心光芒 | ① V4 原先不支持 `Character`/`MergedSkeleton` 外部框架与内联 `R32_FLOAT` 自定义蒙皮流；② 高帧率下跨部位共享 `MergedSkeleton` 存在 `Present()` 帧号跨越与 1 帧相位差触发 `3.16 mm` 校验回退胸口；③ 动态粒子环形缓冲 `CoreFlare` 扩容变 `vb0`/`ib` 哈希需直接用 `ShaderOverride` PS 门控跳过 | 已根治 | `6d6183`（佩洛伊斯 `Pyrois_CHRONOPATTERN`） |
| **KB-080** | 3Dmigoto 狩猎导出型 `GameCbCoupled` 自定义像素着色器（如艾尔妲旗帜布面/星徽实时染色）静态图案生效但动态染色（`BANNER COLOR`）不生效；描述符表型 `IniParams` 在百万槽位无绑定堆上触发 `end > 2048` 退回原版，且局内战斗 `BeginRenderPass` 绑定 `Texture1D IniParams` 易触发 GPU TDR；韩文目录名在中文系统下致 DXC 报 `error reading '...'` | ① 局内战斗在 D3D12 `RenderPass` 内创建 `CUSTOM(UPLOAD) + TEXTURE1D` 返回 `E_INVALIDARG`，且 `shaderFixRoot.Bind()` 失败未回退原版 PSO；② V4 原先整段剥离耦合 `cb0`/`cb1` 的狩猎导出 PS，而运行时若以描述符表注入 `IniParams` 会撞上 Unity 百万槽位 `CBV_SRV_UAV` 堆 `end > 2048` 拷贝上限并屏蔽 `ModDrawSrvLegacy`；③ `IDxcCompiler3::Compile` 将非 CP936 韩文虚拟路径转为 `?` 通配符触发磁盘寻址失败 | 已根治 | `艾尔妲_(韩).zip`（`a2a95c`，`Eldreda_Weapon_Color.ini`） |
| **KB-081** | 3Dmigoto 狩猎导出 PS 尾声染色接通后，全幅图案（如艾尔妲旗帜 `AUGUSTA` / `FAN ART`）仅在旗头挤出一个小图标且残留原版蓝色矩形底框、无法整面旗布变色与全幅铺开 | 狩猎导出星层 PS 除末尾 `SV_Target0` 染色外，还在中段通过 `IniParams[76]` 覆写 `_ST` UV 缩放平移（全幅铺开贴图）、通过 `IniParams[55].z > 1.5` 将 `icb` 矩形遮罩强置为 `1.0`（取消小矩形裁切使整面覆盖），并在尾声直接引用 `t0.Sample` 原始 RGBA（金边混色与 `o0.w = t0.a`）；此外零售版 `@FireFragment` 为多基本块 CFG，中段/尾声分块注入存在 SSA 跨分支不支配风险及 DXC `-O3` 预乘 Alpha 结合律折叠（`mask * (mask * rgb)`） | 已根治 | `艾尔妲_(韩).zip`（`a2a95c`，`eld_star_ps.hlsl` / `eld_star_field_ps.hlsl`） |
| **KB-082** | 多发型切换 Mod（如艾尔妲 Augusta / Eldreda 双发型）出现原版双角陷进新头发顶、发影未替换，且默认发型下头后与肩部拖出大片银色拉伸爆裂三角面 | ① 合一型 `DRAW_TYPE == 1` + `2\|4` 段（`TextureOverrideAugHairShadowBlend`）未被识别为 `PreSkin` + `IbDraw` 双角色段且残留死 `elif 0 / draw = 2037, 0`；② 无自定义 `ib... | 已根治 | `艾尔妲_(韩).zip`（`a2a95c`，`Eldreda_Formal_Dress_Hair.ini`） |
| **KB-083** | 经典 XXMI 角色 Mod（如波可娜）进战斗触发音擎/特殊状态后，腰部、胸口、袖口沿原版衣服轮廓亮出一圈异常橙黄色辉光 | 早期 ZZMI 导出器将战斗自发光/音擎遮罩图命名为 `*StockingMap`（如 99.1% 纯黑 `BC7_UNORM_SRGB`），`AttachClassicXxmiSiblingTextures` 未识别 `*StockingMap` / `*GlowMap*` / `*WengineFx*` 直接丢弃，导致战斗沿用原版发光图 | 已根治 | `45c488`（波可娜 `波可娜-og清凉.7z`） |
| **KB-084** | 含 2:1 长方形 UV 贴图的角色 Mod（如格莉丝 `BodyA` 原版 `2048×1024` / Mod `4096×2048`）在战斗/训练场状态下皮肤（肚皮）出现明显像素块与异常光照 | 战斗 8 槽位反虚化布局下，`pb_core.ini` 使用 `ps-t7->width == ps-t7->height` 判定 `$pb_censor = 1`，2:1 非正方形 `MaterialMap` 恒不满足导致 `$pb_censor` 误判为 `0`，`LightMap`/`MaterialMap` 整体错位一格 | 已根治 | `99786e`（格莉丝 `Grace_Comfortable_2.0.7z`） |
| **KB-085** | 同角色双皮肤合一 Mod（如耀嘉音原皮+时装）仅原皮生效、时装全丢且连双皮共用 `Hair` 也丢失；跨角色多形态合集包（如挽昼艾尔妲+德蕾琪娜+林德薇恩 `3in1`）仅命中单一角色 | ① `Dx11ProfileMatcher` 单次仅选最高分单一 `(Profile, Skin)` 丢弃其余皮肤/角色；② 归属他皮的精确 IB（如 `02d8a2cb`）在主皮肤走模糊兜底误撞 `Hair` 触发越界保护连带跳过整个 `Hair` | 已根治 | `f2051f`（耀嘉音 `Astra_Yao_-_Luxurious_Seduction_(QD).7z`）与 `大中小挽昼 (3in1).zip` |
| **KB-086** | 新版自包含 `ZZMS`（MergedSkeleton v2）角色 Mod（如知更鸟 `robin_honmei_knit_free_version.zip`）导入后整头与全身严重爆模拉伸炸裂三角面 | V4 原先仅识别旧版 `namespace = MergedSkeleton` 外部框架，未识别自包含 `ZZMS`（`ResourceZZMS_Components` + `CommandListZZMS_Skin_*` + `ResourceZZMS_SkinPosition/Blend/Params_*`），导致 `Hair` 内联蒙皮与 `Body` 合并骨架双双漏建 `PreSkin`，新 IB 跨拓扑读取原版 VB0 | 已根治 | `robin_honmei_knit_free_version.zip`（知更鸟自包含 `ZZMS`） |
| **KB-087** | 经 `[System] extra_libraries` 同时挂载 ReShade + DLSS 5 NR / RenoDX 与 Project Bunny `d3d12.dll` 时出现三类症状：① `ReShade64.dll` 拒载（`err=1114`）；② 3D Mod 全部失效或启动崩溃；③ 登录进主城后在 `d3d12core.dll+0x232f36` / `nvwgf2umx.dll+0x85b557` 报 `0xc0000005` 并死锁卡死 | ① 非 `.asi` 名触发 ReShade 根目录 `ReShade.ini` 检查；② `D3D12ProxyRuntime::Initialize` 提前清零 `gDeferredInitPending` 致 `DXGIHooks::Install()` 与 `extra_libraries` 并发产生交叉 COM 包装层；③ `d3d12.dll` 缺标准 `IID_ReShadeUnwrappedObject` 且 `dlss5-nr` 从 `NVSDK_NGX_Parameter` 取出 `Output/Depth/MotionVectors`（含拷贝型深度图）时默认其已是原生 `ID3D12Resource*`，直接传入原生 `ResourceBarrier` / `CopyResource` | 已根治 | 实机验证（`d3d12.dll` `v1.3.54.2` @ `ace4ffd` + `ModManager` `v3.1.0`） |
| **KB-088** | 自包含 `ZZMS`（MergedSkeleton v2）角色 Mod（如知更鸟 `robin_honmei_knit_free_version.zip`）站立正常但走路时帽子与腿部抽搐；另记 `compute_scope = recording` 跨 `CustomShader` 读 `cs-t2` 致 `nvlddmkm` 153 页错误 | ① `Resource_Body_SkinnedOut` 与 `Resource_V4_ZZMS_Palette_Body` 缺失 `compute_scope = command_list + compute_full_write = 1`，多帧并发写覆盖且破坏 `vb0/vb3` 双帧运动向量；② `generic_zzms_palette_assemble_dx12.hlsl` 原先按 `matchedSeq` 强迫主体回退 `N-1` 帧骨骼；③ `compute_scope = recording` 不向后续 `CustomShader` 发布（`publishToLaterDraws=false`），跨 CS 传递必须用 `command_list` | 已根治 | 实机验证（知更鸟 `robin_honmei_knit_free_version.zip` @ `64cd854`） |
| **KB-089** | 含后蒙皮 `copy vb0` 顶点形变 CS（如吊带/丝袜张力 `Tension.hlsl`）的 Mod 转换失败报 `v3-draw-compute-dispatch`；若改用 Draw 段双 VB 显式切换 `vb0`/`vb3` 会导致走路严重 TAA/DLSS 残影且帧数明显下降 | ① `DiscoverAndHoistPostSkinMorphChains` 原先仅认 `so0` 生产者与 CS 内部绑定槽位，未支持 IB Draw 段 `copy vb0` 与调用方绑定 `cs-t*`/`cs-u*`；② Typed `RWBuffer<float>` 缺少 `R32_FLOAT` + `generic_f32_to_vb40_dx12.cso` 桥接；③ Draw 段手工写 `vb0`/`vb3` 会将当前帧写入上一帧 `vb3` 归零运动矢量并破坏 `IndependentDraw` 与 `command_list` 池化 | 已根治 | 实机验证（林德薇恩 `SunbringerMod(Lindverne)VK.zip`） |
| **KB-090** | 集成 `KatMatcapFX` 油光/湿身/乳胶特效 + 2D 动态文本菜单（`FormatText` CS + `DrawText` GS/PS）+ 多路 `RWTexture2D` 烘焙（肤色/纹身/乳晕/发色）的复合角色 Mod 转换受阻，且实机依次暴露：① 油光/湿身失效；② 2D 菜单文字缺失、整体乱码复用最后一行且字号错乱；③ 角色闪烁 / 切丝袜整身纯黑 / 后脑发染色不全；④ 纹身/肤色/乳晕调色与面妆失效；⑤ 开启肤色与油光后兔女郎服与丝袜串成肉色暗褐块 | ① V4 与 `pb_core.ini` 缺原生 `KatMatcapFX` 3 层叠加管线及缺失文件 `cs-t*` 清理；② `DX12PresentCommandLists` 未在 Compute/Copy/Clear 前冲刷已入队图形绘制且 `DX12ClearNamedComputeBuffer` 漏把 `StructuredBuffer` 列入可清零白名单；③ Present 文本 CS 被误提升进 `PreSkin_Body`；④ `OffscreenBakeBuilder` 未对无尺寸 `mode=uav` + BC7 `= copy` 推导静态 `RWTexture2D`；⑤ `DX12ModRuntimeLoad` 未按 `ifDepth == 0` 过滤条件几何导致不开阿黑颜时面妆被 `hasMatchPreSkinOutput` 拦截；⑥ `pb_core.ini` 的 `CharTexDimGuard` 拒接 `16×16` 贴图、轮廓启发式未豁免 `RWTexture2D (28)`，且 `[ResourceKMCSavedT5]` 误挂 `alias_scope = draw` 在独立缓存阻塞后把 `ps-t5` 还原为 `null` | 已根治 | 实机验证（`44b326` 简·漪光夜曲 `janedoe_sensual_rabbit.rar`） |
| **KB-091** | 启用普罗米娅等带 `FaceShadow`（`handling = skip`）或 `Face` 纯贴图替换的角色 Mod 后，同屏 NPC（如斯科特哨站罗兰）整张脸部完全消失只剩空壳头发，或邻近同索引数角色面部串贴图（DX11 下完全正常） | `DX12HashIaBufferContentView` 为纯元数据哈希（按缓冲字节长与格式），同索引数网格必撞 IB 哈希（普罗米娅 `FaceShadow` 与罗兰脸部同为 `7716` 索引 `fdacae0c`，普罗米娅 `Face` 与猫又 `Face` 同为 `10404` 索引 `d553a64f`）；无 PreSkin 的 `Skip` / `PureTex` 段原先仅靠同命名空间活跃度守卫，当角色与同索引数 NPC 同屏时直接误杀 NPC 脸部 | 已根治 | 实机验证（`f0ef65` 普罗米娅 `炫目女巫.rar`） |
| **KB-092** | 多形态切换 Mod（多 IB 拼接）转换被 V4 IR 校验阻断报 `[IR_DRAWINDEXED_OUT_OF_BOUNDS] 多 IB 合并后的 drawindexed(...) 超出总索引数`，且主部位 `Body` 独立贴图切换段报缺失历史贴图哈希 | ① 源 INI 作者手误写了超出子 IB 实际长度的 `drawindexed`（`62703 > 61203`），DX11 静默截断读 0，但 `GeometryMergePass.TryPlanSequentialMultiIbMergeAst` 拼接多 IB 时未按子 IB 实际长度截断 `count`；② `profiles/eldreda.json` 默认皮肤缺 `knownDx11TextureHashes` | 已根治 | 实机验证（`8fbaeb` 挽昼·艾尔妲 `bunny_girl_v30.zip`） |
| **KB-093** | 启用通用反虚化 Mod 后，仪玄普攻残影、琉音技能分身虚影、蕾米埃尔强化技残影等技能残影全部变成不透明实体（关闭反虚化后恢复正常） | 旧版 `ProjectBunny-DX12-CensorRemover-Universal` 的 DXIL `[ShaderRegex]` 将 `fcmp ... 0x3FEE1E1E20000000` 后的 `br i1` 一刀切改写为 `br i1 false`，连同靠同一 4×4 Bayer 抖动分支淡出的技能残影/特效淡出、角色阴影与墙体遮挡淡出一并关闭；而在 ZZZ 3.4 中，28 个角色 dither PS 按三类 cbuffer 布局拆分近距与特效因子（普通同行第 1 操作数、跨行脸/眼第 2 操作数 `.w`、3 因子深度预通道/描边内层第 1 操作数 `.z`），误删任意一组都会导致残影实体化或深度预通道 Early-Z 棋盘穿孔 | 已根治 | 实机验证（`d4a21f` / `bb2455` 仪玄普攻残影、`3073aa` 琉音技能虚影；`ProjectBunny-DX12-CensorRemover-Universal-v2.zip`） |
| **KB-094** | 琉音（Dialyn）含技能传送门召唤物的 Mod（`Portals/`）转换时 6 个传送门网格全部被跳过导致技能 Mod 不生效，且报 `Body` 缺贴图预警；放技能时分身虚影实体化 | ① 站街角色界面不放技能抓不到战斗瞬态召唤物，[dialyn.json](file:///d:/ProjectBunny-Test/ModManager/profiles/dialyn.json) 缺 `PortalsAMain`/`PortalsBMain`/`PortalsHeelsA`/`PortalsHeelsB` 四个技能传送门网格与 `Face` 贴图哈希 `ad65abbf`；② 同属 `fb79e60e` / `98b395be` 共享 IB 的 A/B 传送门需配 `dx12Vb1Hash` 区分；③ 技能虚影实体化同属 `KB-093` 旧版反虚化问题 | 已根治（4 传送门+虚影）；镜像双胞胎巨掌记为边界 | 实机验证（`3073aa` `琉音-Shortcake-Dialyn_(NSFW).zip`） |
| **KB-095** | 含 DX11 SM5.0 DXBC `ShaderRegex` 实时丝袜/反照率引擎 + `MPhysics` 胸臀弹簧物理的复合角色 Mod 转换后丝袜与物理全部消失；接入实时视角菲涅尔插值后实机帧率从 80 FPS 暴跌至 28 FPS | ① DX11 混淆 DXBC `ShaderRegex`（改写 `o0` Albedo 及 `N·V` 菲涅尔）原先整段剥离，且 `BonePaletteRewriteCompute` 未识别 `MPhysics` 多布局骨骼弹簧物理 CS；② 性能暴跌由四层热路径叠加导致：`DX12NullGraphicsSrv` 单槽缓存抖动致 `dxcompiler.dll` 占 19.66%、`DX12CustomCompute` 每次调度 `CopyGlobals` 深拷贝 3000+ 字符串、`IndependentDrawCache` 拒绝持久 `RWTexture2D` 导致每帧全量重跑 `RunTextureOverride`、以及全分辨率辅助光学基纹理放大 4K 显存带宽 | 已根治（功能 + 28→70+ FPS 性能实机验证通过） | 实机验证（`fc6cd2` 挽昼·艾尔妲 `SunbringerMod(Eldreda)_Unfinished_(1).zip`） |
| **KB-096** | 含 34 次方各向异性油光丝袜、10 贴图 `t72..t84` 屏幕空间 `ddx/ddy` 接缝边缘光及 RabbitFX 发光纹身的 DXBC `ShaderRegex` 角色 Mod，离屏 3 节点烘焙无法 1:1 复现像素级光照/高光/描边交互 | 离线 `RWTexture2D` 烘焙受限于预计算节点近似，无法实时访问主 PS 像素级 `ddx/ddy`、原生光照/法线/视角向量及多 MRT（`o0`/`o2.w`/Outline）与 RabbitFX 深度预通交互；且 ZZZ 3.4 新增多款描边 PS 未纳入全局目录 | 已根治（`PB_DXIL_INLINE_V2` 主路径，WARP `H7-38a/b` + 522/522 单测通过） | `eldredaol_v131.zip`、`fc6cd2` `SunbringerMod(Eldreda)_Unfinished_(1).zip` |
| **KB-097** | 含 8K 超大贴图或未压缩 DDS/PNG 的角色 Mod 显存占用与 4K 带宽过高，但直接无差别缩放压缩会破坏 2D UI 清晰度、计算着色器锁维贴图、16-bit 精密贴图与 PNG sRGB/Linear 色彩空间 | Converter V4 缺乏按语义角色与管线依赖自动区分的可选贴图压缩引擎 | 已根治（默认 `Off`，可选 `Balanced` / `Compact`） | 8K / 未压缩 DDS & PNG 角色 Mod |
| **KB-098** | 依赖外部共享物理库 `KatJiggerPhysic`（不随角色包附带）+ 10 通道多寄存器 `ShapeKey`（`cs-t51..t60`）+ 防御性 `KatMatcapFX\Clear` 的角色 Mod 转换报 12 个未解析变量与 `v3-skip-missing-draw`；手工合入物理库后胸臀物理仍不生效且前 4 个身材滑条错乱 | ① `KatJiggerPhysic` 规范要求角色包仅带 `MPhysics/*.buf` 不内置库文件，且 `PreSkinChainBuilder` 未静态折叠变量型 `vs-t0->size >= $minSize` 亦未提升调用前 `Resource\KatJiggerPhysic\* = ref ...` 占位绑定；② `HlslDx12Shim.BuildShapeKeyPipelines` 仅匹配 `cs-t5[1-9]`（漏 `t60`）且未按寄存器号区分多寄存器 `x70/x71/x72`；③ `BodyUsesKatMatcapFxTransitively` 误把单独 `Clear` 当作 KMC 绘制且 `PortIniValidator.HasTransitiveDraw` 漏认 `CommandList\PB\KMCDraw` | 已根治（内置合成 + 全量 525/525 单测通过） | 菲欧妮·蕾法爱菈 `Phoenix Midnight 1.1`（`phoenix_b667f.zip`） |
| **KB-099** | `KatMatcapFX` 角色 Mod 实机残留三项问题：① 大世界油光/湿身/丝袜/高跟鞋高光变成「一格一格」三角面分格且脚踝处出现硬分界；② 丝袜 `matcap_blend = 3`（Multiply）及省略 `blend` 的乳胶/油光发白或丝袜失效；③ 简「漪光夜曲」选角界面鞋跟刀翼未隐藏 | ① ZZZ 3.4 全部 `@toonFragment` 的 VS→PS 插值布局为 `TEXCOORD2 = N`、`TEXCOORD3 = T`、`TEXCOORD4 = B`（旧 `pb_kmc_apply.hlsl` 误按 `T/B/N` 读取导致直接拿含 357–420 处 UV 岛跳变的副切线 `B` 当法线），且存在大世界（`cb0[117..119]`）与角色展示（`cb0[119..121]`）两套列主序 `unity_MatrixV` 布局，旧版硬编码 `cb0[123..124]` 回退 `ddx/ddy(wp)` 进一步叠加逐三角面分格；另 PS 不可声明 `SV_IsFrontFace` 以免 `CompilePsAdaptedToUpstreamStage` 跳过 VS 签名适配；② `pb_core.ini` 缺 `Screen (2)` / `Multiply (3)` 混合 PSO、默认 `$kmc_blend = 0`（原版 `1` Add），且 `[ResourceKMCMc1..3]` 误挂 `alias_scope = draw`；③ [jane-doe.json](file:///d:/ProjectBunny-Test/ModManager/profiles/jane-doe.json)「漪光夜曲」漏收 1-bone 鞋跟刀翼 `ShoeAC`（DX11 `f7a304e8` → DX12 `Part5` `13e68e0a`） | 已根治（实机验证通过 + 527/527 单测通过） | 简·漪光夜曲 `44b326` `janedoe_sensual_rabbit.rar`、菲欧妮 `Phoenix Midnight 1.1` |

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

### KB-050：混合 `so0` 跨部件借用 + 生产者无绘制 `handling = skip` 占位段导致上半身爆模

- **实机症状**：
  - `奥菲斯魅魔-建模炸裂.zip` 进游戏后上半身严重炸裂拉丝，下半身不生效。
- **取证与排查过程**：
  1. 源 INI 中生产者部位的 IB 段仅写 `handling = skip`（无 `drawindexed`），实际绘制全部在中段借用 `vb1` 后落在消费者 IB 段内。
  2. `Dx11ProfileMatcher` 在匹配段时先按 `InlineVb1Texcoord` 抢配而非优先 `SectionName.Contains(draw.Dx11Hash)`，且 `HasOwnMeshDraw` 将无绘制 `handling = skip` 占位段误判为已有自身绘制，导致混合借用拆分失效；拆分后 `IrVerificationPass.CheckVertexAndIndexBounds` 又未跳过 `BorrowedSo0ScopeOp` 触发 `IR_DRAWINDEXED_OUT_OF_BOUNDS`。
- **通用修复方案**：
  - `Dx11ProfileMatcher.cs`：优先按 `SectionName.Contains(draw.Dx11Hash)` 匹配；`HasOwnMeshDraw` 排除无实际绘制语句的 `handling = skip` 占位段。
  - `IrVerificationPass.cs`：新增 `EnumeratePrimaryOps`，主 IB/VB 越界校验跳过 `BorrowedSo0ScopeOp`（借用域自带独立 IB/VB 绑定）。
  - 回归单测：`ConverterV4GraphCompilerTests.V4Converter_SplitsHybridSo0Borrow_WhenProducerHasDrawlessIbStubAndMidSectionBorrowedVb1`。
- **适用边界**：所有跨部件混合 `so0` 借用且生产者仅留 `handling = skip` 占位段的 DX11 Mod。

---

### KB-051：共享图集等价类自动传播 & DBMT 哈希注释格式兜底

- **实机症状**：
  1. `狩野樱Evelyn-贴图错误.zip` 转换后主体正常，但头发、翅膀、尾巴、肩甲等可调配件贴图回退原版。
  2. `Alice -yyzj- V1贴图错误.rar`、`Alice_泳装皮 贴图错误.rar` 多个子部件贴图错乱/回退原版。
- **根本原因**：
  1. 多个部件共用同一套角色图集时，指纹库往往只给其中一个部件登记了 `knownDx11TextureHashes`，其余共享图集部件漏登导致旧版 `this =` 纯贴图段无法关联。
  2. 部分 DBMT 导出 Mod 使用 `; <ibHash>_<idx>_<texHash>_Hash_<SlotMap>` 注释格式，原解析器未覆盖该变体。
- **通用修复方案**：
  - `Dx11ProfileMatcher.cs`：新增 `BuildSharedAtlasGroups` 共享图集等价类构建与两阶段传播（汇总等价类 `KnownDx11TextureHashes` 池，并对等价类内无歧义的未建档 `SiblingTextures` 自动传播）；补充 DBMT `; <ibHash>_<idx>_<texHash>_Hash_<SlotMap>` 注释兜底解析。
  - 更新 `profiles/evelyn-chevalier.json` 与 `profiles/alice-thymefield.json`。
  - 回归单测：`ConverterV4GraphCompilerTests.V4Converter_PropagatesSharedAtlasTextures_AcrossEquivalenceGroupWithoutManualPerPartHashes`。
- **适用边界**：所有多部件共享图集角色（无需再手工把同一批贴图哈希复制到每个部位），以及 DBMT 新版注释格式导出的 Mod。

---

### KB-052：大世界半透明薄纱（`BodyC`）ShaderOverride 契约缺失导致描边 Pass 铺满不透明正面

- **实机症状**：
  - `林德薇恩-夏日泳装.rar` 在角色界面薄纱（`BodyC`）呈正常透肉白蓝纱，但在大世界先后表现为：① 亮品红 `#FF00FF` → ② 原版黑红蕾丝 → ③ 不透明暗蓝绿纱（完全失去透肉感）。
- **取证与排查过程**：
  1. 通过 `pbmm capture --metadata` 抓取大世界 `FrameAnalysis-2026-12-27-111614/log.jsonl`，定位到 `BodyC`（`d2e39bd7`, `start_index=70746, index_count=192`）在大世界共有 3 次绘制：
     - `call=785`（`ps=1c472eb14974c127`）：半透明主色 Pass 1（`t3=Diffuse`, `t4=Normal`, `t5=4x4 censor`, `t6/t7=BC6H_UF16`, `t10=depth`）；
     - `call=791`（`ps=76cdc9a0f188b4e0`）：半透明主色 Pass 2（`t3=Diffuse`, `t4=Normal`, `t5/t6=BC6H_UF16`, `t14=depth`）；
     - `call=797`（`vs=46caa70b543c6cf0`, `ps=fbbfc85f9f7cf461`）：**大世界半透明描边 Pass**（无 Normal，`t2=Diffuse`, `t3/t4=BC6H_UF16`, `t5=1024x32 ramp`, `t6=depth`）。
  2. 同帧 `BodyA` 主色与描边 PS 分别为 `32b7f5e35fa1f857` 与 `1535d3f1a8b3e11f`。
  3. 此前 `ZzzShaderContractCatalog` 仅登记了角色界面的 `ShaderOverride`（`36b2c3c37e57ca47`/`bfff786484e2c872` → `filter_index = 1`，`6ca74992200d35ca` → `filter_index = 2`），大世界这批着色器全部落为 `ps == 0`：
     - 导致薄纱 `if ps != 2 && ps != 4` 无法跳过描边 Pass `fbbfc85f9f7cf461`；
     - 且 `if ps == 1 || ps == 3` 落入 `else` 分支执行带 `cull = none`（无 `depth_write_mask = ZERO`）的 `CustomShader`，关闭了描边 Pass 原有的正面剔除，直接把暗色不透明描边着色器画满整个薄纱正面，遮盖了底层半透明主色 Pass。
  4. 同时 `BodyC` 的 `skipPbSlots: ["LightMap"]` 需要通过 `$\PB\skip_lightmap = 1` 透传给 `pb_core.ini`，避免 `ps-t5/t6` 覆写 `BC6H_UF16` 槽位。
- **通用修复方案**：
  - `ZzzShaderContractCatalog.cs` & `V4DrawEmitter.cs`：将大世界角色主色 PS（`32b7f5e35fa1f857`、`1c472eb14974c127`、`76cdc9a0f188b4e0` → `filter_index = 1`）与大世界角色描边 PS（`1535d3f1a8b3e11f`、`fbbfc85f9f7cf461` → `filter_index = 2`）正式合入全局着色器契约目录，所有转换产物自动发射对应 `[ShaderOverride_PS_*]`。
  - `Dx12ModService.cs`（`pb_core.ini`）& `V4DrawEmitter.cs` & `PortIniValidator.cs`：新增共享变量 `$\PB\skip_lightmap` 并在 `skipPbSlots: ["LightMap"]` 部位绘制前后自动置位/复位；`pb_core.ini` 新增 `ps-t6 == 53/54/56` 描边分支（置 `$pb_is_outline_pass = 1` 并按 `$skip_lightmap` 安全绑定 `ps-t2/t3/t4`）。
  - 回归单测：`V4Phase5StaticSlotTruthTests.V4_ExternalDeltaTime_AndBodyCSkipLightMap_LowerCleanly`、`V4_EmitsOverworldCharColorAndOutlineShaderFilters_WhenSlotFixColorPredicateUsed`。
- **适用边界**：所有含 `$\SlotFix\is_color_shader` / `$\SlotFix\is_outline_shader` 或 `cull = none` 半透明薄纱/披风/裙摆的 DX11 Mod，在角色界面与大世界统一生效。

---

### KB-053：`BorrowedSo0ScopeOp` 跨部件借用段与 `CommandList\PB\RFXDraw` 冲突致上身持续撕裂

- **实机症状**：
  - `daisymeow_miyabi_elegant_gown_-_simple_toggle_bc85d.zip`（星见雅）在 KB-047 补齐 `TextureOverride_PreSkin_Hair` 与中段 `vb0 = Resource_Hair_SkinnedOut` 切换后，进游戏上身胸口仍然撕裂成大片粉色三角面，而下身腿部/黑丝/裙摆完全正常。
- **根本原因**：
  - 宿主段 `TextureOverride_Body_BodyA_2Draw` 启用了 RabbitFX，`DrawLoweringPass` 在 `BorrowedSo0ScopeOp` 中段切换 `vb0`/`ib` 后仍将借用绘制路由到 `CommandList\PB\RFXDraw`（内部调用 `scope = caller` 的 `CustomShader\PB\RFXCutoutDepth / RFXCutoutColor`）。
  - `d3d12.dll` 的 `scope = caller` `CustomShader`（`DX12ShaderOverrideRuntime.cpp` / `DX12IaReplacement.h`）不会捕获父 `[TextureOverride]` 中段重绑的 `vb0`/`ib`，导致上身借用绘制仍以宿主下身 `Resource_Body_SkinnedOut` 作为 `vb0` 渲染。
- **通用修复方案**：
  - `DrawLoweringPass.cs`：`BorrowedSo0ScopeOp` 内部固定 `EnableRabbitFxRouting = false`，借用子段统一走直接 `drawindexed` 以正确生效中段 `vb0 = Resource_*_SkinnedOut` 与借用 IB（实机验证星见雅上身撕裂彻底消失）。
- **适用边界**：所有跨部件 `so0`/`vb0` 借用且宿主段启用了 RabbitFX 的 DX11 Mod。

---

### KB-054：3D `BLEND_FACTOR` `[CustomShader*]` 裸 `blend =` 污染大世界运动矢量致鞋子虚影

- **实机症状**：
  - `daisymeow_astra_wedding_dress_simple_toggle.zip`（耀嘉音婚纱）在大世界下水晶高跟鞋（`[CustomShaderHeels]`）边缘出现明显灰色纵向拖影虚影；若粗暴加 `depth_write_mask = zero` + `write_mask[2/3] = 0`，延迟管线中悬空在背景地砖前的鞋跟又会整块消失。
- **根本原因**：
  1. 源 INI 的 `[CustomShaderHeels]` / `[CustomShaderBra]` 写了裸 `blend = ADD BLEND_FACTOR INV_BLEND_FACTOR`，在 DX12 下会广播到全部 8 个渲染目标（`o0..o7`），将大世界延迟渲染 GBuffer 的 `o1/o2/o3`（法线 / 材质 / 运动矢量）一起做 50% 混合，破坏运动矢量从而触发 TAA/DLSS 虚影。
  2. 同时宿主段启用了 RabbitFX，`DrawLoweringPass` 将 `[CustomShader*]` 内的 `drawindexed` 误路由成 `run = CommandList\PB\RFXDraw`，切去 `RFXCutoutDepth/Color` 覆盖了自身的 `BLEND_FACTOR` 混合状态。
- **通用修复方案**：
  - `V3ScheduleEmitter.SanitizeCallerBlendCustomShader`：对无显式 `blend[N]`/`write_mask[N]` 的 3D caller-PSO 裸 `blend = ... BLEND_FACTOR ...` 自动展开为 `scope = caller` + `blend[0]/alpha[0] = <expr>` + `blend[1..3] = disable`（保留深度写入与 `o1..o3` 完整法线/运动矢量，仅对 `o0` 做半透明混合）。
  - `DrawLoweringPass.cs`：`CustomShader*` 辅助段不启用 `EnableRabbitFxRouting`，始终保留直接 `drawindexed` 以尊重自身 PSO 状态覆盖。
  - 回归单测：`Dx11ConverterPipelineStageTests` 断言 `BLEND_FACTOR` 展开为 `blend[0]/alpha[0]` + `blend[1..3] = disable`。
- **适用边界**：所有使用裸 `blend = ADD BLEND_FACTOR INV_BLEND_FACTOR` 的 3D 半透明鞋/饰品/薄纱 `[CustomShader*]` Mod。

---

### KB-055：Caller-Bound Copy-Back `RWBuffer<float>` 身材变形 CS 自动闭环接入 PreSkin

- **实机症状**：
  - `[LL] Remielle Ultimate Alpha - LEWDHAND Ver.zip`（蕾米埃尔 `月夜密语`）2D 菜单换装正常，但打开 `RESIZE SLIDERS` 拖动 `Breasts` / `Ass & Pelvis` / `Thighs & Legs` / `Arms & Shoulders` / `Chest & Waist` 滑块身材无任何变化。
- **根本原因**：
  1. 源 Mod 使用 LLMenuEXT 静态骨骼缩放管线（`LLMEXT_RESIZE_SKIN.hlsl`），模式为 `cs-u5 = copy <BasePos>` → `run = ResizeModifier` → `<OutPos> = copy cs-u5`，输出 `RWBuffer<float>`（10 floats = 40B/顶点）并在 DX11 下由 SkeletonMerge 读取。
  2. 原 V4 `PrecompileCallerBoundCopyBackMorphShaders` 仅编译了 `.cso`，留下 4 处断链：① `cs-u5 = copy` 与带 `filename =` 的 `<OutPos>` 无 DX12 `ALLOW_UNORDERED_ACCESS` 权限；② `t52/t53/t54` 保持 `type = Buffer` + `copy` 而非 `StructuredBuffer` 直绑；③ `_PreSkin` 残留 `stride = 40` 导致 `Buffer<float>` 仅读 1/10 长度；④ `CustomShader_Body/Part4_Skin` 仍读静态 `Resource_*_Position` 且 `generic_lbs_skin_raw40_dx12.cso`（`ByteAddressBuffer` RAW SRV）与 `DXGI_FORMAT_R32_FLOAT` `RWBuffer` 不兼容。
- **通用修复方案**：
  - 新增两个通用 SM6 着色器至 `bundled-skills/port-dx12-mods/shaders/`：
    - `generic_copy_f32_dx12.{hlsl,cso}`（`Buffer<float>` → `RWBuffer<float>` 按 10 floats/顶点拷贝）；
    - `generic_lbs_skin_f32_dx12.{hlsl,cso}`（以类型化 `Buffer<float>` 直读 `DXGI_FORMAT_R32_FLOAT` `RWBuffer` 执行 4 权重 LBS 蒙皮，零 RAW 视图格式冲突）。
  - `PreSkinChainBuilder.PrecompileCallerBoundCopyBackMorphShaders`：自动解析 HLSL `StructuredBuffer` SRV 槽（升级 `type = StructuredBuffer` 并剥离 `copy`）与 `RWBuffer<float>` UAV 槽，识别 `cs-uN = copy <BasePos>` + `run = <Morph>` + `<OutPos> = copy cs-uN` 模板并自动改写为 `CustomShader_V4_CopyPos_*` → 直绑 `cs-uN = <OutPos>`，同时把 `<BasePos>` 设为纯 `DXGI_FORMAT_R32_FLOAT`（去 `stride = 40`）、`<OutPos>` 设为 `type = RWBuffer`。
  - `PreSkinPlanAssemblyPass`：检测到部位源位置资源命中 `CopyBackMorphTargetsByOutPos` 时，自动将蒙皮着色器切为 `generic_lbs_skin_f32_dx12.cso`、输入 `cs-t0` 接 `<OutPos>`，并在对应 `[CommandList_PreSkin_<Part>]` 中注入 `run = <TransformCmdList>`。
- **适用边界**：所有采用 `cs-uN = copy <BasePos>` + `RWBuffer<float>` 原地变形 + `<OutPos> = copy cs-uN` 模式的 LLMenuEXT ResizeSystem / 身材滑块 Mod（兼容同时启用 `MultiPartSkeleton` 的多部件骨架合并角色）。

---

### KB-056：未声明只读 `$var` 的单分支 `if` 守卫在 DX11 (ZZMI) 无条件执行，V4 合成 `= 0` 致黑丝/配饰消失

- **实机症状**：
  - `daisymeow_yixuan_divine_bird_-_simple_toggle_61b8a.zip`（仪玄）在 DX11 (ZZMI) 下连体黑丝（`stockings`）等部位正常显示，转 DX12 后黑丝完全消失。
- **根本原因**：
  1. 作者制作 `Simple Toggle` 免费精简版时，直接从源 INI 的 `[Constants]` 与 `[KeySwap*]` 中删掉了 `$swapkey1/3/7/10/11/12`，但 `[CommandList_IB_Yixuan_身体_Component1]` 中仍保留了 `if $swapkey12 == 1 ... drawindexed = 46962,575409,0 ... endif`。
  2. 在 DX11 3DMigoto / ZZMI 下，遇到引用未声明变量的 `if $swapkey12 == 1` 时，表达式解析失败并直接丢弃该 `if` 行（不压入流程控制栈），导致块内 `drawindexed` **落到外层无条件执行**（黑丝常驻显示，只是不可切换）。
  3. Converter V4 原 `EnsurePbActiveAndDeclaredGlobals` 无差别把所有未声明全局 `$var` 合成 `global $var = 0`，反而使 `if $swapkey12 == 1` 变成合法且恒为 `false` 的死分支，导致黑丝被隐藏。
- **通用修复方案**：
  - `PresentAndControlFlowPass.UnboxUndeclaredReadOnlyIfGuards`：在 `EnsurePbActiveAndDeclaredGlobals` 之前，识别所有**既未在 `[Constants]` 声明、也从未在任何 `[Key*]` 或赋值语句中被写入**的全局 `$var`，将其所在的单分支 `if` 守卫（无 `elif`/`else`）直接剥离并展开块内语句为无条件执行（忠实还原 DX11 ZZMI 语义），不再合成 `global $var = 0`；被 `[Key*]` 或赋值写入过的漏声明变量（如 `$orphan_color`）仍继续合成 `= 0`。
  - 回归单测：`V4Phase3DrawLoweringAndControlFlowTests.PresentAndControlFlowPass_UnboxesUndeclaredReadOnlyIfGuards_PreservingDx11SimpleToggleMeshes`。
- **适用边界**：所有作者删掉 `[Constants]`/`[Key*]` 但保留 `if $var == 1` 块的免费精简版 Mod（如 DaisyMeow `Simple Toggle` 系列）。

---

### KB-057：带 `match_first_index` 的条件隐藏段被判为 `SkipOnlyRangeDraw` 致无条件 `handling = skip`（棺材/配饰永久消失）

- **实机症状**：
  - `Roxy -yyzj-.7z`（洛克茜）转 DX12 后，身后的棺材（武器 `W1..W5`，原按 `/` 切换 `$W`）、腰饰（`yaobu`/`yaobu2`，按 `8` 切换 `$Y`）与眼镜（`yanjing`/`yanjing2`，按 `$swapkey13` 切换）全部默认永久消失。
- **根本原因**：
  1. 与 **KB-022**（不带 `match_first_index` 的 `PureTex` `IsSkipOnly` 段）不同，这类条件隐藏段带有 `match_first_index = 0`（或具体子段偏移），在 `V4SemanticAnalyzer` 因 `hasFirst == true` 被归入 `ibDraws` 而非 `skipOnlyOverrides`。
  2. `GeometryMergePass` 用 `ContainsHandlingSkip(stmts)` 递归匹配任意层级的 `handling = skip`，将其统一归类为 `CompiledDrawKind.SkipOnlyRangeDraw`（未区分顶层无条件与 `if` 条件分支）。
  3. `DrawLoweringPass` 按 `Draw3D` 模式的 `HeaderDropKeyRegex` 丢弃了 `handling`，而 `V4DrawEmitter` 对 `SkipOnlyRangeDraw` 硬编码输出无条件 `handling = skip`，丢弃全部 `if` 守卫。
- **通用修复方案**：
  - `DrawLoweringPass`：对 `CompiledDrawKind.SkipOnlyRangeDraw` 且无顶层 `handling = skip`、含 `IniIfChainStmt` 的段，改用 `DrawLoweringMode.PureTexture` 降低 `effStmts` 以完整保留 `if ... / handling = skip / endif` 控制流与变量改写。
  - `V4DrawEmitter`：发射 `SkipOnlyRangeDraw` 时，若 `dp.Operations` 含降低后的 `handling = skip` 指令，输出 `$pb_active = 1`、active flags 与 `LoweredDrawOpPrinter.PrintOps(dp.Operations)`，不再硬编码无条件 `handling = skip`；无条件 `SkipOnlyRangeDraw` 与 `ReplacedPreSkinEmptySubpartSkip` 保持原逻辑不变。
  - 回归单测：`ConverterV4GraphCompilerTests.V4Converter_PreservesConditionalGuard_OnRangeSkipOnlyTextureOverride`。
- **适用边界**：所有带 `match_first_index` / `match_index_count` 且通过 `if $var == ... / handling = skip`（或条件 `ib = null`）控制原版部件显隐切换的 DX11 Mod。

---

### KB-058：含 `ShaderFixes\help.ini` 提示的换装/随机/存取 `CommandList` 被整段连坐剥离，导致大批 `[Key*]` 与 2D 菜单按钮失效

- **实机症状**：
  - `[LL] Remielle Ultimate Alpha - LEWDHAND Ver.zip`（蕾米埃尔）头发颜色（`0`）与部分单件快捷键正常，但套装预设切换（`Alt+,` / `Alt+.`）、随机换装（`Delete/Home/PgUp/PgDn/Ins/End`）、一键重置（`Backspace`）、槽位存取（`Shift/Ctrl+方向键`）共 17 个热键全部失效，2D 菜单对应按钮点按无反应。
- **根本原因**：
  1. 原 Mod 在 `CommandListLLMenuApplyOutfit`、`CommandListRandom0..5`、`CommandListResetAll`、`CommandListSaveA..P`、`CommandListLoadA..P` 的换装变量赋值末尾附带了 3 行可选的 `ShaderFixes\help.ini` 屏幕提示（`Notification` / `FormatText` / `notification_timeout`）。
  2. `Dx11ModFrontend.CollectUnsupportedPresentCommandLists` 只要检测到 `CommandList*` 出现 `ShaderFixes\help.ini`，不区分是否为纯弹窗段便将整段加入 `strippedOut`，随后的级联循环也未检查段内是否存在实质性的变量赋值，把上游调用者（`CommandListCycleOutfitPrev/Next`、`CommandListSLSlot1..4*` 等共 51 个 `CommandList*`）一并剥离，最终导致 `V4DrawEmitter` 丢弃所有 17 个 `[Key*]` 且 2D 菜单按钮变成空壳。
- **通用修复方案**：
  - `Dx11ModFrontend.CollectUnsupportedPresentCommandLists`：新增 `HasSubstantiveBodyOutsideHelpIni` 与 `HasSubstantiveNonRunStatements`，含 `ShaderFixes\help.ini` 的 `CommandList*` 仅当剥离外部库行（及 `$creditinfo` 一次性标志）后不再有其他实质性语句时才整段剥离（纯版权弹窗 `CommandListCreditInfo` 仍干净移除；含换装赋值的 `CommandList*` 保留，由 `DrawLoweringPass` 逐行安全剥离 `help.ini` 提示行）；级联循环同样不再连坐含变量赋值的段。
  - 回归单测：`ConverterV4GraphCompilerTests.V4Converter_PreservesKeyAndCommandList_WhenHelpIniNotificationCoexistsWithStateUpdates`。
- **适用边界**：所有在换装预设、随机器、重置或槽位存取 `CommandList` 中混写 `ShaderFixes\help.ini` 提示通知的 LLMenu / 3DMigoto Mod。

---

### KB-059：含 2D UI `handling = skip` 段的 Tier-2 UI 主题包被拒并落入 3D 管线，导致 2D UI 图错贴到角色头发

- **实机症状**：
  - `Jane.zip`（简 2D UI 主题包）转换后在游戏里没有任何 UI 替换效果，反而把 2D UI 贴图（`05.dds`）直接糊在了简的 3D 头发上。
- **根本原因**：
  1. `Jane.zip` 为纯 2D UI 主题包，使用简的 3D IB 哈希 `3275b812` + `run = CommandListSkinTexture` 作为角色在场被动探针，并在 `main.ini` 中对 2 个非 3D 的 UI 元素哈希（`3a2610c0`、`ada6d12a`）写了 `if $isTextureActiveJane == 1 / handling = skip / endif`。
  2. `V4UiTexturePackageConverter.Contains3dGeometryOrMultiSlotMaterialDirectives` 对任意 `handling` 赋值一刀切返回 `true` 拒绝该包，导致落入 3D 角色转换管线；3D 管线把 `Film.ini` 中紧随 `CommandListSkinTexture` 探针后的 2D UI 贴图 `05.dds` 误关联为 `Hair` 部位的 3D `Diffuse` 贴图，并丢弃了全部真实 UI 替换段。
- **通用修复方案**：
  - `V4UiTexturePackageConverter`：不再在预筛阶段一刀切拒绝 `handling`，改为在哈希查表阶段精准拦截——仅当 `handling` 命中 3D 角色 IB/VB 哈希（`dx11CharHashToDx12Ib`）或 `this =` 命中已知 3D 角色贴图哈希（`known3dCharTextureHashes`）时拒绝（防止误吞 3D 隐藏件/面妆包）；同时在 `SanitizeStatements` 剥离 DX11 专属 `run = CommandListSkinTexture`，并为重映射的 3D 角色探针自动补齐 `allow_duplicate_hash = true`。
  - 回归单测：`V4UiTexturePackageConverterTests.Tier2DynamicUiPack_WithUiHandlingSkipAndSkinTextureProbe_IsClassifiedAsUiNot3dHair`。
- **适用边界**：所有含条件隐藏 UI 元素（`handling = skip`）或 `CommandListSkinTexture` 角色在场探针的 Tier-2 动态 2D UI 主题包。

---

### KB-060：含混淆 `.assets` 缓冲扩展名的 Mod 转换成功但导入报「安装包缺少文件」

- **实机症状**：
  - `可爱毛衣.7z`（照 `Zhao-Lunette By ShaoJiang`）V4 转换成功且零错误，但导入安装时报错：`安装包缺少 port_v2.ini 引用的文件或目录：PortMeshes\de5321b3-6e58-454a-8129-3192702361e9.assets`。
- **根本原因**：
  1. 源 Mod 打包工具将顶点/索引缓冲文件命名为 UUID + `.assets` 扩展名，`V4AssetPackager.CopyAsset` 按原文件名正常写入 ZIP 的 `PortMeshes\` 目录。
  2. `Dx12ModService.InspectPackage` 在解包校验阶段按 `AllowedAssetExtensions` 白名单过滤条目，因白名单未包含 `.assets` 将所有缓冲文件滤除，随后校验 `port_v2.ini` 的 `filename =` 引用时触发缺文件异常。
- **通用修复方案**：
  - `Dx12ModService.AllowedAssetExtensions`：补充 `.assets`、`.asset`、`.bytes`、`.res`、`.webp` 常见资产扩展名（继续严格拦截 `.exe`/`.dll`/`.ps1` 等可执行文件）。
  - 回归单测：`Dx12ModServiceTests.InstallZip_AllowsObfuscatedAssetsExtension`。
- **适用边界**：所有使用 `.assets` / `.asset` / `.bytes` / `.res` / `.webp` 等非 `.buf`/`.dds` 扩展名封装网格或贴图资源的 DX11/DX12 Mod 包。

---

### KB-061：切换千夏后角色界面画面冻结、大世界 3D 黑屏仅剩 2D UI

- **实机症状**：
  - `qianxia.zip`（千夏 `Sunna`）V4 零错误转换并安装后，在角色界面切到千夏时画面立刻冻结，进入大世界后整个 3D 场景黑屏，只剩 2D HUD/UI 可见。
- **取证与排查过程**：
  1. 检查 `sunna-qianxia-v4\port_v2.ini` 发现生成了 `[TextureOverride_Part8_Part8A_3PureTex]`：`hash = 7070e9fb`、`match_first_index = 0`、`match_index_count = 6`，在 `$pb_skin_active == 1` 且默认 `$tamagotchi == 1` 时执行 `handling = skip`。
  2. 核对 `profiles/sunna.json`，`Part8`（拓麻歌子屏幕）为 `originalVertexCount = 4`、`indexCount = 6` 的 1-bone 单位矩形 Quad；手动注释该段并热重载后画面冻结与大世界黑屏立即消失。
- **根本原因**：
  - 引擎全屏后处理、画面 Blit 与大世界 3D 合成 Pass 均复用同一个 **4 顶点 6 索引标准单位 Quad IB**（`0,1,2,0,2,3`，哈希 `7070e9fb`）。
  - 在 DX12 下仅凭 `hash` + `match_first_index = 0` + `match_index_count = 6` 发射 `PureTex` / `Skip`（尤其带 `handling = skip`）无法区分角色 4 顶点挂件屏幕与全屏后处理 Quad，角色激活时直接将整帧 3D 合成 Pass 跳过，导致角色界面冻结、大世界黑屏只剩后续 2D UI。
- **通用修复方案**：
  - [`V4DrawEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs)：新增 `IsSharedUnitQuadRange(CharacterPartProfile part, PartDrawRange range)`（判定 `FirstIndex == 0 && IndexCount == 6 && (PreSkin is null || PreSkin.OriginalVertexCount <= 4)`），在 Standalone Skip、UncoveredSkip 与分组 PureTex 发射阶段自动跳过此类共享单位 Quad IB，并输出 `[V4 Guard]` 注释。
  - 回归单测：[`V4Phase4ThinEmitterAndVerifierTests.Emit_SkipsSharedUnitQuadIbPureTexAndSkipOverrides_ToPreventFullscreenBlitCollision`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase4ThinEmitterAndVerifierTests.cs)。
- **适用边界**：所有角色皮肤中以 4 顶点 6 索引标准单位 Quad IB 作为纯贴图覆盖或隐藏目标的挂件屏幕/指示牌部位。

---

### KB-062：铃默认皮肤 Mod 下半身整截消失、头发混叠与左耳环残留

- **实机症状**：
  - `kagamine_rin_belle_a2ddf.zip`（镜音铃）进游戏后下半身完全消失、头发一半原版深蓝一半镜音黄；修好主体后左耳仍残留原版耳环。
  - `levi_belle_sensualbunny.zip`（`VibrantManager`）腰腿缺失，V4 预检报 `BelleStoreLegsA` 越界骨骼保护（最大骨骼 34 >= 当前 27 根）。
- **取证与排查过程**：
  1. 扫描 `Rin01HairBlend.buf` / `BelleStoreHairBlend.buf`（DX11 IB `aa9ffb85`）最大有效骨骼为 `34`（35 根骨骼）；`Rin01LegBlend.buf` / `BelleStoreLegsBlend.buf`（DX11 IB `e6afd8d1`）最大有效骨骼为 `24`（27 根骨骼）。
  2. 核对 [`profiles/belle.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/belle.json) 默认皮肤发现：`91dbea7b`（27 骨骼，实际为 Legs）被误命名为 `Hair` 且同时塞进了 `aa9ffb85`、`e6afd8d1` 与 `36513718`；`36513718`（35 骨骼，实际为 Hair）被命名为 `Part3` 且也挂了 `aa9ffb85`。
  3. 铃默认皮肤站场执行免重启 `pbmm profile probe --character belle --skin default --json`，精准命中缺失的 `Earrings`（`07920753` → DX12 `67f7fd9d`，756 索引，4 骨骼）与 `FaceShadow`（`403eace9` → DX12 `311d98bd`，4494 索引，35 骨骼）。
- **根本原因**：
  - 早期指纹库合入时未按 `boneCount` 与 `originalVertexCount` 交叉校验，将 `Hair`（35 骨骼）与 `Legs`（27 骨骼）的 DX11/DX12 哈希混写在同一部位导致双哈希碰撞与假越界保护，同时漏收小配件 `Earrings` / `FaceShadow`。
- **通用修复方案**：
  - 修正 [`profiles/belle.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/belle.json) 默认皮肤：解耦 `Hair`（`36513718` ↔ `aa9ffb85`，35 骨骼）与 `Legs`（`91dbea7b` ↔ `e6afd8d1`，27 骨骼）并清理交叉的 `knownDx11VbHashes` / `knownDx12*Hashes`；补录 `Earrings`（`67f7fd9d`）与 `FaceShadow`（`311d98bd`）。
  - 实机复测 `kagamine_rin_belle_a2ddf.zip` 转为 `readiness: 1`（0 警告 0 错误），7 个部位全命中，耳环与刘海阴影正常隐藏。
- **适用边界**：全部基于铃默认皮肤（`default`）制作的 DX11 角色 Mod。

---

### KB-063：`CommandList` 段名含空格被 `run =` 正则与命名空间扁平化截断，致整具身体退化为 `IsNullIb` 消失

- **实机症状**：
  - `Yi Xuan_C1-yyzj-V2.rar`（仪玄 `墨形影踪`）转 DX12 后，进游戏角色头部以下全部消失；检查转换 ZIP 发现无 `PortMeshes/` 目录、`isV3PreSkin = false`，`BodyA / BodyB / BodyC` 全被降级为无条件 `handling = skip`。
- **根本原因**：
  1. 源 INI 的绘制命令列表段名含空格（`[CommandList_IB_Yi Xuan_C1_身体_Component1]`），IB 段通过 `run = CommandList_IB_Yi Xuan_C1_身体_Component1` 间接执行全部 `drawindexed`。
  2. 多 INI 扁平化时，`NamespaceResolver.RewriteSingleFullTarget` 落入 `UnqualifiedSectionOrResRegex`（不允许空格），在空格处截断为 `CommandList_IB_Yi` 导致调用目标未被重命名；同时 `Dx11ConverterIr.HasTransitiveDrawCall`、`V4SemanticAnalyzer.RunLineExpandRegex`、`PreSkinPlanAssemblyPass`、`PortIniValidator` 与 `ModDiagnosticService` 中的 `run = ([^\s;]+)` 均在空格处截断。
  3. 导致 `HasTransitiveDrawCall` 返回 `false`，`V4SemanticAnalyzer` 将 `BodyA / BodyB` 误转为 `IsNullIb = true`，连带丢弃 `Body` 的 `PreSkin` 与全部网格资产。
- **通用修复方案**：
  - `NamespaceResolver.RewriteSingleFullTarget`：无反斜杠的目标先做 `localSymbolsByDoc` / `symbolsByNamespace` 整串精确查表，再走正则替换。
  - `Dx11ConverterIr.HasTransitiveDrawCall`、`V4SemanticAnalyzer.RunLineExpandRegex`、`PreSkinPlanAssemblyPass`、`PortIniValidator`、`ModDiagnosticService`：将 `run =` 目标捕获从 `[^\s;]+` 放宽为 `[^;\r\n]+` 并 `.Trim()`。
  - 回归单测：`ConverterV4GraphCompilerTests.V4Converter_PreservesSpacedCommandListDraws_AcrossMultiIniFlattening`。
- **适用边界**：所有 `CommandList` / `CustomShader` / `Resource` 段名包含空格的 DBMT / Catter 导出 DX11 Mod（单 INI 与多 INI 扁平化场景均覆盖）。

---

### KB-064：双皮肤共享同 IB 网格的条件 `LightMap` 覆写漏合并，致胸腹/大腿残留原版灰暗脏斑

- **实机症状**：
  - `Aria_Robot皮肤上有黑圈.zip`（爱芮机器人形态 2，一套包同时适配 `默认皮肤` 与 `不和谐音`）转 DX12 后，胸口、腰侧、下腹与大腿残留大片原版服装 AO 阴影/灰暗脏斑。
- **根本原因**：
  1. `profiles/aria.json` 中 `default` 与 `不和谐音` 两套皮肤的 `Form2Body`（共用同一 DX12 IB `e5209571`）均未登记 `knownDx11TextureHashes`。
  2. 补齐两套皮肤各自的 `ps-t5` 哈希（`default`：`ba534b39`/`a588ea59`；`不和谐音`：`263f8811`/`99f9094c`）后，双皮肤单包按 `$active4 == 0` / `$active4 == 1` 分别条件覆写两套皮肤的 `LightMap`；原 `Dx11ProfileMatcher` 仅查当前命中皮肤的哈希、且遇到 `DistinctNormalizedBodies.Count > 1` 时直接 `continue` 跳过，导致另一套皮肤的 `LightMap` 漏绑。
- **通用修复方案**：
  - `profiles/aria.json`：为 `default` 与 `不和谐音` 两套皮肤的 `Form2Body` 各自补齐 `ps-t3..t6` 真实 DX11 贴图哈希。
  - `Dx11ProfileMatcher`：新增 `IsStrictlyConditionalThisOverride` 判定；对共享同一 `Dx12IbHash` 的同角色兄弟皮肤，自动池化其中严格受 `if` 守卫的 `this =` 覆写哈希；当同一槽位命中多个严格条件覆写体时，按归一化内容去重（自动折叠 `.1024` 别名）后合并为同一 `SiblingTextures` 路由，双皮肤条件分支完整保留。
  - 回归单测：`ConverterV4GraphCompilerTests.V4Converter_MergesDualSkinConditionalLightMaps_OnSharedIbPart`。
- **适用边界**：所有单包同时适配同一角色多套共享网格皮肤、通过标志位（如 `$active4 == 0/1`）条件切换多组 DX11 贴图哈希的 Mod。

---

### KB-065：单 IB 源 INI 残留起点越界死 `drawindexed` 触发 `IR_DRAWINDEXED_OUT_OF_BOUNDS` 硬阻断

- **实机症状**：
  - `某樱-伯尼丝.zip`（`Burnice Cowgirl v1.0`）转换失败，报错 `[IR_DRAWINDEXED_OUT_OF_BOUNDS] drawindexed(13866, 222960, 0) 超出索引缓冲 Resource0Burnice1111AIB 长度 222960`。
- **根本原因**：
  - Mod 作者在 Blender 删减腰带子网格后，未删除源 INI 中的 `if $down == 0 / drawindexed = 13866, 222960, 0`，其 `startIndex == ibIndexCount` 起点即越界。DX11 硬件会静默忽略该无效绘制，而 V4 `IrVerificationPass` 对 `start >= indices.Length` 一律判为 `Error` 硬阻断。
- **通用修复方案**：
  - `DrawLoweringPass.cs`：对单 IB 场景（无 `So0StaticPlan` / `MultiIbStaticPlan` / 跨部位动态借用）计算物理 IB 总索引数 `SingleIbIndexCount`；在 `LowerDrawStmt` 遇到 `dCount >= 0 && dStart >= maxIdx` 时直接剪枝该死绘制，并写入 `V4_PRUNED_DEAD_DRAWINDEXED` 警告（保留对负值与真实部分越界的校验）。
  - `IrVerificationPass.cs`：`Verify` 仅清理自身 Pass 的旧诊断，不再覆盖上游 Pass 产出的告警。
  - 回归单测：`V4Phase4ThinEmitterAndVerifierTests.DrawLoweringPass_PrunesOutOfBoundsDeadDrawIndexed_WhenStartReachesSingleIbEnd`。
- **适用边界**：所有单 IB 网格因手工精简/删除尾部子网格而遗留 `start >= ibIndexCount` 死 `drawindexed` 的 DX11 Mod。

---

### KB-066：多变体 `Texcoord` 源包缺失某变体 `.buf` 文件导致 `vb1` 悬空未定义资源报错

- **实机症状**：
  - `某樱-星见雅.zip`（内嵌 `Miyabi_Hair_Mod_V1.4_Standalone/MiyabiHairMod.ini`）转换失败，报错 `段 [TextureOverride_Part3_Part3A_5Draw] / [Part3B_6Draw] 引用了未定义的资源 [Resource_ns_ini1_MiyabiHairMod_MiyabiHairTexcoordLongSideBangsLongSide]`。
- **根本原因**：
  - 源压缩包漏打包了某发型变体的 `Texcoord.buf`。`PreSkinPlanAssemblyPass` 在扫描多变体 `distinctTcs` 时正确跳过了缺文件的变体，但后续对 `vg.TexcoordSectionBody` 做文本重写时仅替换了 `tcRename` 中的有效资源名，导致缺失文件的 `vb1 = Resource_*` 原样残留在 `TexcoordBlock` 中。
- **通用修复方案**：
  - `PreSkinPlanAssemblyPass.cs`：收集缺失资源或 `!Vfs.HasBytes(...)` 的 `missingTcs` 集合，输出 `V4_MISSING_VARIANT_TEXCOORD` 警告，并在重写 `TexcoordBlock` 时将悬空 `vb1` 自动回退到同部位首个有效变体缓冲 `tcVariants[0].OutputResName`。
  - 回归单测：`V4Phase4ThinEmitterAndVerifierTests.PreSkinPlanAssemblyPass_FallsBackMissingVariantTexcoordBuf_WithoutDanglingResource`。
- **适用边界**：所有多变体 `vb1`（Texcoord）条件切换且源包漏打包个别 `.buf` 的 DX11 Mod。

---

### KB-067：混合 `[Present]` 条件块泄漏 Compute Shader 与可选插件变量（`KatFXMatcap` / `CustomPhysicsLib`）未中和

- **实机症状**：
  - `艾尔妲_(韩).zip` 转换失败，同时报：① `[Present]` 直接或间接调用了计算着色器 `CustomShader_ns_EldredaWeaponColor_EldWeaponBake`；② 未解析的外部跨命名空间变量 `$\KatFXMatcap\char_id` / `char_style` / `char_strength` 及 `$\CustomPhysicsLib\ZZMI\available`。
- **根本原因**：
  1. `PresentAndControlFlowPass.CollectComputeCommandLists` 未将 `CustomShader` 本身（含直接声明非 `null` `cs =` 的段）加入 `computeCommandLists`；且 `PartitionPresentSectionInstances` 仅在顶层语句「纯 compute」时才剥离到 `DeferredPreSkinComputeStmts`，一旦同一个 `if` 块内同时混合了 2D UI/普通调用与 Compute 烘焙调用，整块就会落入 `[Present]`。
  2. `ExternalLibraryAdapter` 未登记可选 DX11 插件 `KatFXMatcap` 与 `CustomPhysicsLib`，且其外部变量正则未允许二级反斜杠路径（如 `$\CustomPhysicsLib\ZZMI\available`）。
- **通用修复方案**：
  - `PresentAndControlFlowPass.cs`：`CollectComputeCommandLists` 纳入 `texCsNames` 及显式声明非 `null` `cs =` 的 `CustomShader`（严格排除 2D 图形段常见的 `cs = null`）；将 `PartitionPresentSectionInstances` 升级为递归 `SplitPresentStmt`，按分支精确拆分混合 `if` 块中的 Compute 与非 Compute 语句，并在 `FilterPresentStmt` 中同步过滤外部插件语句。
  - `ExternalLibraryAdapter.cs`：扩展 `StrippedExternal*Regex` 支持多级命名空间路径 `[A-Za-z0-9_.\\-]+`，并以 `SafeDegraded` 注册 `KatFXMatcap` 与 `CustomPhysicsLib`。
  - 回归单测：`V4Phase4ThinEmitterAndVerifierTests.PresentAndExternalVars_SplitsMixedComputeFromPresent_AndNeutralizesKatFxAndCustomPhysicsLib`。
- **适用边界**：所有在 `[Present]` 混合调用 2D 菜单与 Compute 贴图烘焙的 Mod，以及含可选第三方插件 `KatFXMatcap` / `CustomPhysicsLib` 钩子的 Mod。

---

### KB-068：GBK (CP936) 编码中文文件名 `.zip` 在 .NET 8 下解码乱码致全部 PreSkin 丢失

- **实机症状**：
  - `某樱-叶瞬光.zip` 预检命中 23 个网格，但直接转换 `.zip` 报 `检测到 3D 网格替换但产物未生成完整的 PreSkin 或替换 IB`（`diagnostics.isV3PreSkin: false`）；解压到目录再转换则所有 18 个部位 PreSkin 全部正常生成。
- **根本原因**：
  - 该压缩包由中文 Windows 打包工具生成，中文文件名（如 `0YE身体Position.buf`）采用 GBK (CP936) 编码且未置位 ZIP UTF-8 标志位（`flag_bits & 0x800 == 0`）。.NET 8 `ZipFile.OpenRead` 默认按 UTF-8 解码，所有中文路径出现 `\uFFFD` 替换字符，导致 `ModSourceVfs.ResolvePath` 无法匹配任何中文 `.buf`/`.ib`，全部 `PreSkin` 变体被跳过。
- **通用修复方案**：
  - `ModSourceVfs.cs`：新增 `OpenZipReadWithEncodingFallback`，先按默认 UTF-8 打开 `.zip`，一旦检测到任意条目 `FullName` 含 `'\uFFFD'`，自动注册 `CodePagesEncodingProvider.Instance` 并以 `Encoding.GetEncoding(936)` 重开（.NET 规范对置位 `0x800` 的 UTF-8 条目仍优先走 UTF-8，混装包同样兼容）。
  - 回归单测：`V4Phase4ThinEmitterAndVerifierTests.ModSourceVfs_DecodesGbkEncodedChineseZipEntries_AndIgnoresCsNullInCustomShader`。
- **适用边界**：所有在中文 Windows 下打包、未设 UTF-8 标志位且包含中文资产文件名的 `.zip` Mod 压缩包。

---

### KB-069：多 INI 对同一部位（如 `FaceShadow`）各自声明条件 `handling = skip` 时第二个被静默丢弃

- **实机症状**：
  - `某樱-星见雅.zip`（主体 `Miyabi.ini` + 独立发型包 `MiyabiHairMod.ini`）切换刘海（`Alt + ↑`）后，额头上依然残留原版齐刘海阴影（`FaceShadow` 未隐藏）。
- **根本原因**：
  - `Miyabi.ini`（`if $controlHair == 2 && $Bangs != 0`）与 `MiyabiHairMod.ini`（`if $Bangs != 0`）均针对同一 `FaceShadow` IB（`acff032e` → DX12 `c288a668`）声明了条件 `handling = skip`。`V4DrawEmitter` 第 10 节逐条遍历 `IsSkipOnly` 计划，首条发射后立即将 `c288a668:0:6702` 加入 `emittedDrawRangeKeys`，导致第二条（独立发型包的刘海阴影隐藏条件）被去重直接丢弃。
- **通用修复方案**：
  - `V4DrawEmitter.cs`：将第 10 节 `IsSkipOnly` 计划按 `(drawHash, PartId)` 分组（与第 12 节非 Skip `PureTex` 一致）；若同组含无条件 `handling = skip` 则直接发无条件隐藏，否则将所有条件 `if ... / handling = skip / endif` 去重合并进同一个 `[TextureOverride_<PartId>_Skip_<N>]` 段顺序输出。
  - 回归单测：`V4Phase4ThinEmitterAndVerifierTests.Emit_MergesMultipleConditionalSkipOverrides_ForSamePartAcrossSubInis`。
- **适用边界**：所有主 INI 与附加子 INI（发型/配饰扩展包）同时对同一原版部件（`FaceShadow`、发饰、披风等）声明条件 `handling = skip` 的多 INI 组合 Mod。

---

### KB-070：多 INI 延迟移入 `[CommandList_PreSkin_*]` 的 Compute 贴图烘焙因缺少子 INI `$*_active = 1` 置位而静默跳过

- **实机症状**：
  - `艾尔妲_(韩).zip` 补齐 `Weapon` 指纹后，武器预设换色生效，但自定义调色盘滑块调节完全无反应。
- **根本原因**：
  - 原 DX11 `[Present]` 在本帧所有 3D Draw 之后运行，此时子 INI（如 `Eldreda_Weapon_Color.ini`）的 `$ns_EldredaWeaponColor_active` 已被 3D Draw 置 `1`。V4 将 `[Present]` 中的 `CustomShader_ns_EldredaWeaponColor_EldWeaponBake` 提升到 `[CommandList_PreSkin_Body]`（早于全部 3D Draw）执行，但 `V4PreSkinEmitter` 仅输出 `Body` 自己的 `ActiveFlagAssignments`（`$ns_EldredaFormalDress_active = 1`），导致 `if ... && $ns_EldredaWeaponColor_active == 1` 永远判假（上一帧 `[Present]` 已 `post = 0`）。
- **通用修复方案**：
  - `V4PreSkinEmitter.cs`：在首个 `CommandList_PreSkin_*` 发射 `plan.DeferredPreSkinComputeStmts` 前，自动镜像补齐 `plan.LegacyMatch.ActiveFlagsToInject` 与同包 `DrawPlans` 中全部尚未输出的 `$*_active = 1` 标志位，使延迟 Compute 烘焙的活跃状态语义与原 DX11 `[Present]` 完全等价。
  - `V4DrawEmitter.cs`：在发射 2D `RWTexture2D` Compute `CustomShader` 时，若段内写了 `x/y/z/wN =` 且源 INI 省略了 `cs-t120 = IniParams`，自动在 `dispatch =` 前一行补齐 `cs-t120 = IniParams`。
  - `V4AssetPackager.cs`：对 `plan.TextureComputeShaders` 优先调用 `meg.TryPrecompileShaderToSm6Cso` 预编译为零售签名 SM6 `.cso`（与 `OffscreenBakeBuilder` 保持一致），解决裸 `.hlsl` Compute Shader 在零售版游戏运行时无法建出 Compute PSO 导致全部调色盘烘焙输出全黑的问题。
- **适用边界**：所有多 INI 组合包中，子 INI 在 `[Present]` 内通过自身 `$active == 1` 守卫触发 Compute 贴图烘焙的 Mod。

---

### KB-071：纯贴图范围段调用条件辅助绘制触发 `v3-skip-missing-draw` + `[Present]` 非混合 `if` 外部变量漏中和

- **实机症状**：
  - `8d25fb`（艾尔妲 `Formal Dress Ver 1.42(dx12) 4K`）转换失败，报：① `[Present]` 引用未解析外部变量 `$\CustomPhysicsLib\ZZMI\available` / `enable`；② `[TextureOverride_Weapon_WeaponA_1Draw]` 设置了 `handling = skip` 但未执行 `drawindexed`。
- **根本原因**：
  1. `[TextureOverrideEldWeapon]` 本身无 `ib =` 替换也无 `handling = skip`，但调用了内含条件 `drawindexed` 的附加特效辅助段 `CommandListFxBodyRedraw`。`GeometryMergePass` 因 `hasTransitiveDraw == true` 未将其归类为 `PureTextureRangeDraw`，`DrawLoweringPass` 也因传递检测到 helper 里的 `drawindexed` 而跳过补发武器自身主绘制 `drawindexed = 9972, 0, 0`。
  2. `PresentAndControlFlowPass.FilterPresentStmt` 未对非混合 `IniIfChainStmt` 条件和 `IniAssignmentStmt` 右值调用 `ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression`。
- **通用修复方案**：
  - `GeometryMergePass.cs`：当 `so0StaticPlan is null && distinctIbs.Count == 0 && !hasReplacedPreSkin` 且本段自身既无直接 `drawindexed` 也无 `handling = skip` 时，即使调用了含条件绘制的 helper 仍归类为 `PureTextureRangeDraw`。
  - `DrawLoweringPass.cs`：对 `PureTextureRangeDraw` 仅在本段自身未直接发射绘制（`!hasDirectDraw`）时补发 `drawindexed = IndexCount, FirstIndex, 0`。
  - `PresentAndControlFlowPass.cs`：`FilterPresentStmt` 对赋值右值与 `if` 条件统一调用 `NeutralizeStrippedExternalVarsInExpression`。
  - 回归单测：`V4Phase4ThinEmitterAndVerifierTests.PureTexRangeDraw_CallingConditionalHelperWithoutHandlingSkip_StillEmitsPrimaryDraw_AndNeutralizesPresentExternalVars`。
- **适用边界**：所有通过无 `handling = skip` 的纯贴图范围段挂接条件特效重绘 helper，或在 `[Present]` 中检查可选外部插件变量的 DX11 Mod。

---

### KB-072：RabbitFX 宿主调用 `BLEND_FACTOR` `[CustomShader*]` 丢失 `FXMap` 镂空致丝袜纹身出现矩形底块

- **实机症状**：
  - `某樱-叶瞬光.zip`（叶瞬光 `镇海旗袍 v1.1`）在白丝常态下左大腿纹身四周出现明显粉色/肉色矩形条带割裂白丝；开大后红云腿纹覆盖整条左腿呈实心鲜红。
- **根本原因**：
  1. 纹身/红云片面位于腿部网格外侧 `1–4 mm` 处，在 DX11 下同时依赖宿主 `TextureOverride_Part3` 的 RabbitFX `TransparencyMask`（`LG.dds`）`FXMap` 像素镂空裁剪与 `[CustomShader*TransparencyZP0/AZPB]` 自身的 `blend = ADD BLEND_FACTOR INV_BLEND_FACTOR`（`0.8` / `0.85`）。
  2. DX12 为保护 `CustomShader*` 的混合状态（KB-054）对其禁用 `CommandList\PB\RFXDraw` 路由，裸 `drawindexed` 跳过了 `CustomShader\PB\RFXCutoutDepth` 深度预通，导致 `LG.dds` 中 `alpha < 0.20` 的透明底像素未被 `discard` 而是以 80%–85% 不透明度直接混到丝袜上。
- **通用修复方案**：
  - `Dx12ModService.cs`：在 `pb_core.ini` 新增 `global $rfx_cutout_ready = 0` 与 `[CommandListRFXCutoutPrepass]`，在 RabbitFX 镂空激活且非描边通道时先用 `CustomShader\PB\RFXCutoutDepth` 写入非透明像素深度并恢复 `ps-t3`，随后置位 `$rfx_cutout_ready = 1`（深度/阴影通道置 `2`）。
  - `V4CompiledPlan.cs` & `DrawLoweringPass.cs`：记录由 RabbitFX 宿主调用的 `RfxCalledBlendCustomShaders`。
  - `V4DrawEmitter.cs`：对这类单 `drawindexed` caller-PSO `BLEND_FACTOR` `CustomShader`，自动生成保留自身混合状态但改为 `depth_func = equal` + `depth_write_mask = zero` 的 `*_RfxCutout` 段与 `[CommandList_V4_RfxBlend_*]` 包装段（无 RFX 激活时自动回退原段），并将调用点重定向至包装段。
  - `PortIniValidator.cs`：白名单放行 `CommandList\PB\RFXCutoutPrepass` 与 `$\PB\rfx_cutout_ready`。
  - 回归单测：`V4Phase4ThinEmitterAndVerifierTests.RfxHostedCallerBlendCustomShader_WrapsWithCutoutPrepass_AndPreservesBlendFactor`。
- **适用边界**：所有在 RabbitFX `FXMap` 宿主内使用 caller-PSO `BLEND_FACTOR` `CustomShader` 叠加半透明纹身/花纹/薄纱片面的 DX11 Mod。

---

### KB-073：跨部件 `so0` 静态合并遗漏 `[CustomShader*]` 内 `drawindexed` 致腿部消失

- **实机症状**：
  - `26820c`（星见雅 `111Miyabi_v1.0.rar`）迁入新管理器后双腿完全消失、黑色高跟鞋悬空，上身与外套正常。
- **根本原因**：
  - `[TextureOverride_Body_BodyA_4Draw]` 跨部件借用了 `Hair` 的 `so0`，触发 `GeometryMergePass.TryPlanCrossPartSo0Merge` 生成 50,568 索引的压缩 `Body_BodyA_4_Merged.ib`；但 `Walk` 未处理 `IniRunStmt`，遗漏了 `run = CustomShaderTransparency` 内部的 `drawindexed = 92352, 102693, 0`（腿部网格），导致 `start = 102693` 越界于 50,568 索引的合并 IB 之外、腿部完全不绘制。
- **通用修复方案**：
  - `GeometryMergePass.cs`：`TryPlanCrossPartSo0Merge` 接收 `callableStmtsByName`，在 `Walk` 遇到调用含传递 `drawindexed` 的本地 `CommandList`/`CustomShader` 时主动放弃静态压缩合并，回退至动态 `vb0` 借用（完整保留原始 IB 与 `CustomShader` 偏移）。
  - 回归单测：`V4Phase4ThinEmitterAndVerifierTests.CrossPartSo0Merge_DeclinesStaticMerge_WhenCustomShaderIssuesDrawIndexed`。
- **适用边界**：所有同时使用跨部件 `so0` 借用与 `run = CustomShader*` / `CommandList*` 局部 `drawindexed` 的 DX11 Mod。

---

### KB-074：多 IB `CommandListSkinTexture` 堆叠触发段将非脸部未登记 `this =` 误挂至 `Face`

- **实机症状**：
  - `bc0a03`（`薇薇安-吸血鬼-发光1.rar`）与 `1615c2`（`某樱-薇薇安.zip`）进游戏后薇薇安面部被黑/灰/紫杂乱贴图覆盖，眼睛与头发正常。
- **根本原因**：
  - 源 `0.ini` 连续列出 `[TextureOverridefaceIB]`（`39944f20`）与三个未登记雨伞 IB（`S1IB`/`S2IB`/`S3IB`），随后紧跟雨伞贴图 `[TextureOverrideS]`（`e2327fb8`, `this = ResourceS`）。`Dx11ProfileMatcher` 将 4 个 IB 归为同一 `AssociatedSkinTextureIbHashes` 组，在无精确贴图哈希命中时把 `ResourceS` 位置回退误挂到 `Face` 覆写脸部漫反射；同时 `profiles/vivian-banshee.json` 缺少薇薇安旧版脸部漫反射哈希 `7b262ab6` / `66b5da8e`。
- **通用修复方案**：
  - `Dx11ProfileMatcher.cs`：对 `Face` / `EyeBrows` 部位，当来自多 IB `CommandListSkinTexture` 组且无精确 `KnownDx11TextureHashes` 命中时，要求段名或段体显式含 `Face|Head|Makeup|Eye|Brow|Mouth|Pupil|Iris` 词元才允许挂接（脸部从不与武器/雨伞/服装共享漫反射图集）。
  - `profiles/vivian-banshee.json`：为 `Face` 补齐 `ps-t3` DX11 哈希 `7b262ab6`、`66b5da8e`。
  - 回归单测：`V4Phase4ThinEmitterAndVerifierTests.MultiIbSkinTextureGroup_DoesNotAttachUncataloguedNonFaceTextureToFace`。
- **适用边界**：所有在文件顶部集中堆叠 `CommandListSkinTexture` IB 触发段的旧版多部位 DX11 Mod。

---

### KB-075：知更鸟 `手杖` 武器指纹缺 DX11 哈希致武器 Mod 不生效

- **实机症状**：
  - `f5793f`（知更鸟 `[HC]-圣诞装Robin - Santa Girl`）服装正常，但武器仍为原版。
- **根本原因**：
  - `profiles/robin.json` 默认皮肤已收录 `手杖`（`dx12IbHash: "5a206ef9"`, `indexCount: 10758`），但 `knownDx11Hashes` 与 `knownDx11VbHashes` 均为 `null`，导致 `TextureOverrideRobinWeaponA(8341f01e)` 无法命中。
- **通用修复方案**：
  - `profiles/robin.json`：为默认皮肤 `手杖` 补齐 `knownDx11Hashes: ["8341f01e"]` 与 `knownDx11VbHashes: ["986fcd9a", "04e99503", "b78c1cc1"]`（并同步至本地远端缓存）。
- **适用边界**：所有替换知更鸟默认皮肤武器（手杖）的 DX11 Mod。

---

### KB-076：`GameCbCoupled` 自定义 PS 剥离连带丢失静态贴图替换，以及 `ShaderRegex` 与 `match_indexed_draw` 共存约束

- **实机症状**：
  - `艾尔妲_(韩)`（`Eldreda_Weapon_Color.ini`）等通过「`[TextureOverride(ib)] $flag = 1` → `[ShaderOverride(ps)] checktextureoverride = ib; if $flag ... run = CustomShader`」实现旗帜/特效替换的 DX11 Mod，在 V4 剥离耦合游戏 `cb0/cb1` 的 `CustomShader` 后，连带其中的静态 `.dds` 图案替换（如 `Flag_Stigmata / Augusta / FanArt.dds`）也被一并丢弃。
  - 若手工叠加颜色 DXIL `[ShaderRegex]`，在主节写 `x54 = ...` 等 `SetShaderConstant` 动作会把运行时 `directTextureChecksOnly` 拉成 `false`，关闭 `psoAllowsIndependentIndexedFastPath`，导致同 PSO 下的 `match_indexed_draw = 1` 图案覆盖被静默跳过；且对已打 DXIL 补丁的 PSO 做裸 `drawindexed` 重放不如 `scope = caller` 派生 PSO 稳定。
- **根本原因**：
  1. `UnsupportedEffectPruner` 此前直接整段删除 `GameCbCoupledEffect` `CustomShader`，未抢救其中与 HLSL 无关的纯静态文件 `ps-t0..15 = Resource*` 条件绑定分支。
  2. 多 pass 共享同一 IB 的特效部件（如艾尔妲旗帜 IB `698b2f58` 共享布层 `f3aeaa57589c8952` 与星层 `43dc43d74fb09647`）需要按专属 `filter_index` 隔离，并以 `scope = caller` 重放以兼容 DXIL 补丁根签名。
  3. DX12 运行时 `DX12ShaderOverrideIaTargetPlanUtils.h` 将 `[ShaderRegex]` 主节内的 `SetShaderConstant` 判定为 `hasDirectNonTextureEffect = true`，关闭独立 indexed-draw 快速路径。
- **通用修复方案**：
  1. `UnsupportedEffectPruner.cs`：新增 `SalvagePrunedGameCbShaderTextureOverrides`，在删除 `GameCbCoupledEffect` `CustomShader` 前，若该段含 `draw = from_caller` 且包含指向静态文件贴图的 `ps-t0..15` 赋值，自动剥离 `ps =` / IniParams / save-restore 临时资源并保留条件分支与前置依赖变量赋值，去重挂载回上游纯 flag 探针 `[TextureOverride]`（记录 `V4_GAMECB_TEX_SALVAGED`）。
  2. `CharacterProfileModels.cs` / `DrawLoweringPass.cs` / `V4DrawEmitter.cs`：为 `CharacterPartProfile` 新增可选 `PureTextureFilterIndex`；当部件声明专属 `PureTextureFilterIndex` 且皮肤 `shaderFilters` 已注册对应 `filter_index` 时，保留原生 `ps-tN` 槽位、按 `if ps == <idx>` 精准隔离，并使用 `[CustomShader_V4_PureTexCallerDraw_*]`（`scope = caller` + `drawindexed`）重放绘制。
  3. `PortIniValidator.cs`：新增 `v3-shaderregex-const-blocks-indexed-draw` 静态检查警告，提醒将 `[ShaderRegex]` 主节的 `xN/yN/zN/wN` 赋值移至 `[Present]`。
  4. `profiles/eldreda.json`：为默认皮肤 `旗子` 与 `晴夜闲游` 皮肤 `Part4`（`698b2f58`, 3840 indices）补录 `knownDx11Hashes: ["d19943eb"]`、`pureTextureFilterIndex: 91`，并在 `shaderFilters` 中同时登记展示界面星层 PS `43dc43d74fb09647` 与大世界/战斗星层 PS `6032a03abac0d034`（均绑定 `filterIndex: 91`）。（注：战斗场景下的动态颜色替换若需手工写 DXIL `[ShaderRegex]`，严禁对战斗 PS 注入 `t120/IniParams` 以免 `DX12AugmentedRootBindScope::Bind` 失败触发 GPU TDR，需使用不新增 SRV 的贴图隐藏像素编码或等待运行时根签名修复。）
  - 回归单测：`ConverterV4GraphCompilerTests.GameCbCoupledCustomShader_SalvagesStaticPsTextures_AndEmitsCallerScopePureTex`、`ModDiagnosticTests.PortIniValidator_WarnsWhenShaderRegexMainSectionSetsIniParamsWithIndexedDrawOverride`。
- **适用边界**：所有通过「IB 探针 + `ShaderOverride` `checktextureoverride = ib` + `GameCbCoupled` `CustomShader`（含 `draw = from_caller`）」挂载静态贴图替换的 DX11 Mod，以及所有同时使用 DXIL `[ShaderRegex]` 与 `match_indexed_draw = 1` 的 DX12 Mod。

---

### KB-077：`ResolveVbGroup` Step 4 兜底将主部位唯一 VB 误绑至仅换 IB 的次级部位，致左肩爆裂灰片

- **实机症状**：
  - 林德薇恩圣诞装 `lindverne_christmas_dress_v10_726c1.zip`（`f1966f`）预检 `readiness: 1`、0 错 0 警，但进游戏后左肩/上臂出现一团碎裂灰色多边形，且头顶原版双角消失（`normal` 展示图正常）。
- **取证与排查过程**：
  1. 检查源 INI `LindverneNavidad.ini`：`CuerpoA`（`Body`, `c0975bbf`）替换了 VB+IB（72,800 顶点），而 `CuernosA`（`Part3`, `41a44a7a`，双角去黑颈环）**没有任何 `vb0`/`vb1`/`vb2` 覆写**，仅替换了 `ib = ResourceLindverneNavidadCuernosIB`（`max_v=4722`）。
  2. 检查转换产物 `port_v2.ini`：V4 错误生成了 `[CustomShader_Part3_Skin]`，把 `Body` 的 `LindverneNavidadCuerpoPosition.buf` / `Blend.buf` 绑定到 `Part3` 的 `LivePalette` 上，并在 `TextureOverride_Part3_Part3A_4Draw` 中覆盖 `vb1`/`vb2`。
  3. 对 `LindverneNavidadCuernosA.ib` 做顶点统计：`horn tris=3204`、`shared tris=0`、`overlap=3118/3118`、`x` 偏向左侧（`<-0.1` 有 1,000 顶点）、`z=[0.946, 1.426]`，恰好对应 `Body` 的左肩/胸口区域被 `Part3` 索引与 `Part3` 骨骼调色盘错误蒙皮。
- **根本原因**：
  - `Dx11ProfileMatcher.ResolveVbGroup` 的 Step 4 兜底（`sameIniVbs.Count == 1 ? sameIniVbs[0] : null`）未校验该唯一 VB 组的实际归属。当同一 INI 中主部位替换 VB+IB 而次级部位仅替换 IB 剔除原版三角面时，次级部位前 3 步未命中自身 VB 后会盲目借用主部位的 VB 组。
- **通用修复方案**（已实机验收通过并回写 `f1966f` 为 `fixed`）：
  - `src/ProjectBunny.Core/Services/Converter/Dx11ProfileMatcher.cs`：为 `ResolveVbGroup` 增加可选参数 `CharacterSkinProfile? skin = null`（5 处内部调用点传入 `skin`），并在 Step 4 增加 `IsVbGroupOwnedByAnotherPart` 归属守卫——若 `sameIniVbs[0]` 的 `Dx11Hash` / `TexcoordDx11Hash` / `VlrDx11Hash` 明确命中同皮肤另一部位的 `KnownDx11VbHashes`，则返回 `null`，保留次级部位原版 VB/蒙皮/材质，仅替换 IB。
  - 重转验证：`port_v2.ini` 已不再生成 `CustomShader_Part3_Skin`，`TextureOverride_Part3_Part3A_4Draw` 仅执行 `ib = Resource_Part3_Part3A_4_Index` + `drawindexed = 9648, 0, 0`。
  - 回归单测：`V4Phase2BorrowAndGeometryTests.ResolveVbGroup_NeverBorrowsSingleSameIniVbOwnedByAnotherPart`（全量 `ProjectBunny.Core.Tests` 468/468 通过）。
- **适用边界**：所有「主部位替换 VB+IB、次级部位仅替换 IB（保留原版顶点/蒙皮以剔除领环/配饰等三角面）」的 DX11 Mod。

---

### KB-078：`profiles/belle.json` 1-bone 配件误收录旧版合并 IB 哈希 `bea4a483`

- **实机症状**：
  - 铃 `daisymeow_belle_bunny_pajama_simple_toggle.zip`（`efb0f2`）反馈「模型丢失（整个上半身消失），按键不生效」；预检告警 `部位 Part7 (TextureOverride_IB_Belle_leg_Component1) 有 60183/82744 个顶点主权重超出当前游戏 1 根骨骼上限（最大骨骼 66），已自动跳过`。
- **取证与排查过程**：
  1. 扫描 `bea4a483-Blend.buf` 与 `bea4a483-Component1.buf`：`nv=82744`、`multi_bone_verts=50081`，内部混合了 `hair`（骨 `30..66`, 37 根）、`leg.nude`（骨 `0..24`, 25 根）、`headband`（骨 `30,46,51`）、`shoes`（骨 `17..24`）。
  2. 检索 `git log -S bea4a483 -- profiles/belle.json`，确认 commit `caf82ca` 回填历史哈希时误将 `bea4a483` 写入了 1-bone 配件 `Part7`（`9019b547`, 108 顶点，`default` 皮肤）和 `Part5`（`9019b547`, `夏日晴空` 皮肤）。
  3. 同步检查源 `Belle.ini`：作者将 `1817f3ca`（`Body`）的全部 `drawindexed`（`body.nude/bra/sleeves/skirt`）注释并跨 IB 移入了 `bea4a483` 段中，因此 `bea4a483` 被跳过后上半身与 `swapkey2`/`swapkey3` 按键一并消失。
- **根本原因**：
  - `profiles/belle.json` 两处 1-bone 配件误收 `bea4a483`，导致旧版 1.x 合并 IB 撞上 1-bone 骨架越界保护。
- **通用修复方案**：
  - `profiles/belle.json`（已同步 `%LocalAppData%\DX12ModManager\profiles-remote\belle.json`）：移除 `default/Part7` 与 `夏日晴空/Part5` 中误填的 `bea4a483`。
  - 清理后 `pbmm convert check` 不再触发假 `Part7` 越界报错；`efb0f2` 本身仍为 1.x 合并骨架老包（需手工拆分重构旧骨架/跨 IB 迁移），属自动转换边界外。
- **适用边界**：消除 `bea4a483` 与铃 1-bone 配件（`9019b547`）的误碰撞；绝区零 1.x 将 `Hair`（骨 `30..66`）+ `Legs`（骨 `0..24`）合并于同一 IB 的老包不在免 AI 自动转换范围内。

---

### KB-079：ZZMI `Character` + `MergedSkeleton` 自定义双四元数蒙皮生态兼容、200+ FPS 主从 8 槽相干环防闪烁与动态粒子光效 `ShaderOverride` 直接跳过

- **实机症状**：
  - 佩洛伊斯 `Pyrois_CHRONOPATTERN`（门户报告 `6d6183`）原包在 V4 下无法转换（整包 187,393 顶点合并到 `Body`，`Blend.buf` 全为恒等单骨占位，跨 `Body` 62 骨 + `Hair`/右臂 74 骨 + `Part3`/左臂 35 骨采集 179 根骨骼至 `Resource\MergedSkeleton\.Store` 驱动 `FleurAlign.hlsl` / `FleurElbow.hlsl` / `WaistSurface.hlsl`）。
  - 初步消解外部框架后，实机出现：① 双臂与头发僵直无动作或在高帧率（200+ FPS）冲刺/待机时偶发单帧跳回胸口姿态闪烁；② 胸口残留原版紫色星芒光效。
- **取证与排查过程**：
  1. **跨部位相位差与 `Present()` 帧号跨越**：`FleurAlign.hlsl` 的 `aligned(k)` 对 `k >= 64`（`Hair`/右臂与 `Part3`/左臂）执行 `dot(error, error) < 0.00001`（`3.16 mm`）严格几何一致性校验，一旦判假即将全部头发与手臂骨骼回退锁死到 `chest`。Unity 每帧按组件顺序先派发 `Body` 再派发 `Hair`/`Part3`，且在高帧率下 Unity 工作线程录制 PreSkin 会跨越 `Present()`（`GetPresentCount()` / `frame_number` 递增边界），导致基于 CPU `frame_number` 的双槽缓冲约每 0.8 秒混入相邻帧骨骼并触发单帧回退闪烁。
  2. **动态粒子环形缓冲扩容变哈希**：两次实机 `skin-probe` 对比发现，佩洛伊斯胸口紫色核心光效（`indexCount = 246`, `PS = 1f2ef003b641d6a3`）不仅使用每帧变化的动态环形 `IB`，其动态粒子 `vb0` 也会随粒子池扩容从 `3090bdac`（`2,359,296 B`）变为 `a59f6f59`（`2,424,832 B`），且非 `match_indexed_draw = 1` 的 `TextureOverride` 在无 `checktextureoverride` 时不会触发。
- **根本原因**：
  1. V4 前端此前未内置 ZZMI `Character` / `MergedSkeleton` / `Game\UsePalette` 契约消解、DX11 `so0` 延迟重放剥离及 `DRAW_TYPE == 1` 内联 `R32_FLOAT` 自定义蒙皮链提升；
  2. 多部位异步 PreSkin 供骨若依赖全局 `IniParams` 或 CPU `frame_number`，在多线程录制 + 多帧在途 GPU 执行下会产生跨线程覆盖与 `Present()` 边界帧号错位；
  3. 共享动态粒子环形缓冲特效不存在静态 `ib`/`vb0` 哈希，必须在像素着色器 `[ShaderOverride]` 层直接按 `$pb_active == 1 && index_count == N` 拦截跳过。
- **通用修复方案**：
  - **通用零售签名 SM6 着色器**（`bundled-skills/port-dx12-mods/shaders/`）：新增 `generic_dx12_palette_to_merged_skeleton_dx12.{hlsl,cso}`（主部位自增纯 GPU 序列号 `seq`、从部位只读跟随主部位序列头并经 `AllMemoryBarrierWithGroupSync()` 写入各自独立的 8 槽不可变环 `Resource_V4_MergedSkeleton_Donor_<Part>`）、`generic_merged_skeleton_assemble_dx12.{hlsl,cso}`（在消费端命令列表内检索全部供骨部位均已提交的最高公共 `seq` 组装至 `compute_scope = command_list` 的 `Resource_V4_MergedSkeleton_Store`）、`generic_vb40_to_f32_dx12.{hlsl,cso}` 与 `generic_f32_to_vb40_dx12.{hlsl,cso}`。
  - **V4 图编译器通道**：新增 `ZzmiExternalFrameworkPass.cs`，并扩展 `NamespaceResolver.cs`、`HlslSemanticClassifier.cs`、`UnsupportedEffectPruner.cs`、`PreSkinChainBuilder.cs`、`PreSkinPlanAssemblyPass.cs`、`V4PreSkinEmitter.cs`、`DrawLoweringPass.cs`、`V4DrawEmitter.cs`、`Dx11ProfileMatcher.cs` 与 `CharacterProfileModels.cs`（支持 `matchViaVb` + `dx12PsHash` 直接发射 `[ShaderOverride_V4_PartPs_<Part>]` `if $pb_active == 1 && index_count == N / handling = skip`，并自动折叠已剥离局部 `filter_index` 与 `$latch == frame_number`）。
  - **角色指纹与回归单测**：在 `profiles/pyrois.json` 补入 `CoreFlare`（`dx12PsHash = 1f2ef003b641d6a3`, `indexCount = 246`, DX11 `49aa9392` / `ps-t0 = 3dec6f25`）；新增 `V4ZzmiMergedSkeletonTests.cs`（全量 `471/471` 单测通过，200+ FPS 实机验收零闪烁且紫色光芒彻底消除）。
- **适用边界**：所有使用 ZZMI `Character` + `MergedSkeleton` + `Game\UsePalette` 跨部位合骨自定义计算着色器蒙皮（含双四元数、`RWBuffer<float>` 原地顶点流、虚拟 FK/物理）的 DX11 角色 Mod，以及需隐藏原版动态粒子环形缓冲常驻光效的角色。

---

### KB-080：3Dmigoto 狩猎导出 PS `SV_Target0` 动态染色尾声自动切片嫁接、局内 `RenderPass` `IniParams` 防崩溃与韩文虚拟路径 DXC 通配符修复

- **实机症状**：
  - 艾尔妲 `艾尔妲_(韩).zip`（门户报告 `a2a95c`，`Eldreda_Weapon_Color.ini`）补齐局内旗帜星层 PS 指纹（`6032a03abac0d034`, `filterIndex: 91`）后，`BANNER ART`（旗帜图案替换）在角色界面与局内战斗均正常生效，但 **`BANNER COLOR`（6 档预设与 2D 滑块动态旗帜染色）在布面与星徽上均不生效**。
  - 若在局内战斗（D3D12 `BeginRenderPass` 区间）触发 `Texture1D<float4> IniParams : register(t120)` 派生根签名绑定，原先运行时还会因资源创建失败且未回退原版 PSO 而引发 GPU `DXGI_ERROR_DEVICE_HUNG`（TDR）。
- **取证与排查过程**：
  1. 审计 `Shaders/eld_flag_ps.hlsl`、`eld_flag_field_ps.hlsl`、`eld_star_ps.hlsl` 与 `eld_star_field_ps.hlsl`：4 份文件均为 3Dmigoto 狩猎导出的 DX11 原版引擎像素着色器（前 99% 代码原样引用 `cb0[174]`、`cb1[70]`、`icb[]`），仅在末尾 `o0.xyz = r0.xyz * r1.xxx;` 之前插入了仅依赖 `r0.xyz` 与 `IniParams[54..55]` 的纯数学色相/饱和度/明度变换 `EldFlagColor(...)`（星层额外包含 `if (eldD.y > 1.5)` 对彩色图案跳过染色）。
  2. 排查 `D:\ProjectBunny-Source` 运行时发现：① `DX12DerivedRootSignature.cpp` 在 `state.inRenderPass == true` 时调用 `GetCustomHeapProperties(0, UPLOAD) + CreateCommittedResource(TEXTURE1D) + Map(0)`，在独显驱动上直接返回 `E_INVALIDARG`，且 7 处 `shaderFixRoot.emplace().Bind(...)` 调用点未检查 `false` 返回值导致残缺派生 PSO 悬空执行；② `SetPipelineState` 走轻量 `boundGamePipeline` 快路径时 `state->pipelineState` 为空，需统一读取 `state->GamePipeline()` 才能正确派生 `scope = caller` 图形管线。
  3. 对真实韩文压缩包实测时进一步发现：`IDxcCompiler3::Compile` 内部会将位置参数 `sourceVfsPath`（如 `엘드레다 무기+쉐이더 컬러 Ver 1.28/Shaders/eld_star_ps.hlsl`）按系统 ANSI 代码页（中文 Windows 为 CP936）窄化，无法表示的韩文字符被替换为 `?`，触发 Clang 通配符展开错误 `error reading '...'`。
- **根本原因**：
  1. 3Dmigoto 狩猎导出的 DX11 PS 因耦合 DX11 专属 `cb0`/`cb1` 常量缓冲布局无法整份移植到 DX12，而 Converter V4 原先仅抢救其中的静态 `ps-t*` 贴图，未切片提取其末尾可移植的 `SV_Target0` 后处理染色逻辑；
  2. DX12 运行时缺少在 `scope = caller` 派生管线上将预编译 SSA 尾声补丁动态嫁接至任意当前引擎 PS（兼容 SM 6.0..6.6+ 与预乘 Alpha 还原）的能力，且 `RenderPass` 内 `Texture1D IniParams` 分配路径不合法；
  3. `DxcCompilerInterop.InvokeDxcOnce` 未对仅作诊断标签的虚拟路径做纯 ASCII 净化。
- **通用修复方案**：
  - **DX12 运行时（`D:\ProjectBunny-Source`）**：
    - 在 `DX12DerivedRootSignature.{h,cpp}` 中以内容寻址 `D3D12_HEAP_TYPE_DEFAULT` `Texture1D` 缓存 + 提交前队列拷贝（`DX12FlushPendingIniParamsUploads`）替代 `CUSTOM(UPLOAD) + TEXTURE1D`，新增 `DX12ShaderFixRootOrFallbackScope` 守卫全部 7 处 `Bind()` 失败自动回退 `GamePipeline()`，并修复 `DX12IaReplacement.h` / `DX12DerivedRootSignature.cpp` 的 `state->GamePipeline()` 取值；
    - 新增 `DX12DxilPsEpilogue.{h,cpp}` 并在 `DX12ShaderOverrideRuntime.cpp` / `DX12DerivedRootSignature.{h,cpp}` / `DX12IaReplacement.h` 接入 `CustomShader` `scope = caller` + `ps_epilogue = <path.dxilp>`：运行时自动将 `.dxilp` 中的 `IniParams` 读取降级为**零切堆 Root CBV `cbuffer PbIniParamsCbv : register(b0, space120)`（`@dx.op.cbufferLoadLegacy.f32`，`SetGraphicsRootConstantBufferView` 256 字节对齐上传）**——同时兼容 SM 6.0..6.5 `@dx.op.createHandle(i32 57, i8 2, ...)` 与 SM 6.6+ `@dx.op.createHandleFromBinding(..., i8 2)` + `@dx.op.annotateHandle(..., { i32 13, i32 8192 })`，彻底绕开《绝区零》1,000,000 槽位无绑定堆在描述符表切堆时 `end > 2048` 的限制，并与 `ModDrawSrvLegacy`（`descriptor_mirror` `ps-t3` 自定义贴图替换）在同一 `BeginRenderPass` 绘制内零冲突协同；同时修复 `DX12ShaderRegexMatch.cpp::InsertDxilDeclarations` 按 `@函数符号名` 去重（避免零售版 `#0` 属性组与 `.dxilp` `nounwind readnone` 重定义同一 `@dx.op.*` 原型）并保留 `D:\ProjectBunny-preskin-pr` 的 `ILDN` 调试名段兼容，在 `@dx.op.storeOutput.f32` 前自动解预乘 Alpha、执行染色尾声、重预乘并重装零售签名 DXIL 缓存 PSO（通过实机提取的 3 份《绝区零》零售版旗帜/星徽 DXIL 实测校验及 D3D12 实卡单测 `H7-37` `2a-RP` / `2a-EP` / `2a-EP-Bindless` / `2a-EP-RetailIldn` 与 `H6d`）。
  - **Converter V4 与校验器（`D:\ProjectBunny-Test\ModManager`）**：
    - 在 `DxcCompilerInterop.cs` 新增 `IDxcCompiler3::Disassemble` 互操作与 `SanitizeDxcVirtualSourceName` 纯 ASCII 虚拟路径净化；
    - 新增 `PsOutputEpilogueExtractor.cs`（对 `main` 末尾 `SV_Target0` 赋值做纯数学 AST 反向切片，将条件链折叠为单基本块向量 `select` 后经 DXC `ps_6_0 -O3` 编译反汇编产出确定性 `PB_DXIL_EPILOGUE_V1` `.dxilp`，并由 SSA `bufferLoad` + `extractvalue` 精确提取存活 `IniParams` 分量）；
    - 升级 `UnsupportedEffectPruner.cs`、`V4SemanticAnalyzer.cs`、`PresentAndControlFlowPass.cs`、`V4DrawEmitter.cs`、`D3dxIniParser.cs` 与 `Dx12ModService.cs`，跨同 IB 多 Pass 自动优选超集尾声，将公共染色参数置于 `if ps == <fi>` 之外、图案模式参数保留在 `if ps == <fi>` 之内，并在 `run = CustomShader_V4_PureTexCallerDraw_*` 后自动复位 `IniParams`（新增单测 `GameCbCoupled3DmigotoDumpPs_ExtractsDxilPsEpilogue_PreservesIniParamsAndStaticTextures` 与 `GameCbCoupled3DmigotoDumpPs_EpilogueOnlyAndNonDumpReject_GuardsConstantEnableAndPrunesFresnel`，全量 `473/473` 单测通过）。
- **适用边界**：所有基于 3Dmigoto 狩猎导出 DX11 原版 PS 并在输出 `SV_Target0` 前追加 `IniParams` 驱动的色相/饱和度/明度/发光染色尾声（无论是否附带静态贴图替换、无论角色档案是否收录全部子层 PS 哈希、无论位于角色展示界面还是大世界/战斗 `RenderPass`）的 Mod；若特效本身依赖引擎 `cb0`/`v1..vN` 世界法线/视角向量（如菲涅尔边缘光），切片器会自动识别并安全回退剥离。

---

### KB-081：3Dmigoto 狩猎导出 PS 中段 `_ST` UV 缩放平移、`icb` 矩形遮罩覆盖、`t<K>.Sample` 通道别名与多基本块 CFG 支配安全 DXIL 原位嫁接

- **实机症状**：
  - 在 **KB-080** 打通 `SV_Target0` 尾声染色后，艾尔妲 `艾尔妲_(韩).zip`（`a2a95c`）在切换为全幅旗帜图案（`AUGUSTA` / `FAN ART`）时，图案没有铺满整面旗布，而是缩在旗头原版徽章小框内，且旗头周围残留明显**蓝色矩形底框**，整面旗布也未按预期统一变色。
- **取证与排查过程**：
  1. 逐行对比 `eld_star_ps.hlsl` / `eld_star_field_ps.hlsl` 与原版引擎 `@FireFragment`（`43dc43d74fb09647` / `6032a03abac0d034`）反汇编 IR：
     - 作者不仅在末尾改写了 `o0.xyz / o0.w`，还在中段 `t0.Sample` 之前插入了 `IniParams[76]`（`x76..w76`）控制 `_ST` UV `fma`（全幅模式传 `(0.26, -0.5, 0.03, 1.0)` 将贴图铺满整面旗布）；
     - 在 `icb` 通道遮罩 `dot` 之后插入了 `if (eldD.y > 1.5) r0.w = 1.0;`（`z55 == 2` 全幅模式时强置遮罩 `mask = 1.0`，消除原版徽章蓝色矩形窗口限制）；
     - 在尾声中直接引用了不可变的 `t0.Sample` 原始纹素 `r3.xyz / r3.w`（金边高光混合与 `o0.w = r3.w`，避免乘算原版局部矩形遮罩）。
  2. 检查零售版 `@FireFragment` DXIL CFG 发现：函数包含 `discard` 等多分支基本块，`t0.Sample` 位于条件分支块内并不一定支配全部 `storeOutput` 返回块；同时 DXC `-O3` 将 `o0.xyz = rgb * (mask * tex0_a)` 与 `o0.w = mask * tex0_a` 中的 `mask * mask` 结合折叠为 `fmul(fmul(mask, rgb), mask)`，使单层预乘反解残留一层原版矩形 `mask`。
- **根本原因**：
  1. 首版 `PsOutputEpilogueExtractor` 仅反向切片末尾 `o0` 纯数学表达式，将引用 `t0.Sample` 中间寄存器（`r3`）的星层着色器拒绝回退到仅含布面 HSV 的 `eld_flag_ps`，连带导致 `PresentAndControlFlowPass` 把 `x76..w76` 当作死参数剪枝；
  2. 运行时 `DX12DxilPsEpilogue` 缺少对引擎原版 DXIL 中段 UV `mad`、单通道 `icb` 遮罩 `dot4` 的 SSA 锚点匹配与原位 `select` 改写，且未做 CFG 支配树校验与入口块共享 Root CBV 句柄提升。
- **通用修复方案**：
  - **Converter V4（`PsOutputEpilogueExtractor.cs`）**：
    - 自动识别不可变 `t<K>.Sample(...)` 寄存器并映射为合成输入语义 `${texK_r/g/b/a}`（`TEXCOORD1..`），在 `PB_DXIL_EPILOGUE_V1` 头记录 `; tex_inputs = 0`；
    - 自动识别 `uv * cb + cb` 后的 `IniParams[idx]` 条件 `_ST` 覆写及 `dot(cb, icb[...])` 后的 `IniParams[idx].comp > threshold` 遮罩强置，编码为结构化元数据 `; tex_uv_st_override = ...` 与 `; tex_mask_override = ...`，并将关联 `IniParams` 索引并入 `ReferencedIniParamIndices` 防止被死代码剪枝。
  - **DX12 运行时（`DX12DxilPsEpilogue.{h,cpp}`，双仓库同步 `D:\ProjectBunny-preskin-pr` & `D:\ProjectBunny-Source`）**：
    - 在函数首个基本块统一提升单个共享 Root CBV 句柄 `%pb_ep_inih_entry`（消除跨基本块句柄支配隐患）；
    - 构建精确 CFG 支配树（`ComputeCfgDominators`）：当 `@dx.op.sample.f32(t<K>)` 支配目标 `storeOutput` 时直接复用 `%ssa`，否则沿支配边界自动在入口申请 `alloca float`（0.0 初始化、采样处 `store`、`storeOutput` 前 `load`）保证 100% LLVM SSA 支配合法；
    - 原位锚定唯一 `t<K>` 采样坐标 `fmul+fadd` 注入 UV `_ST` `fcmp + select`，原位锚定唯一 `icb` 通道遮罩 `dot4` 注入 `mask = select(..., 1.0, origMask)`，并在解预乘时递归展开 DXC `-O3` 结合律 `factor = fmul(subScale, inA)`；
    - 新增 WARP GPU 像素回读与零售版 `@FireFragment` 容器校验单测（`parity_tests_h7.cpp`），全量 8 套 C++ 运行时审计全绿。
- **适用边界**：所有在 3Dmigoto 狩猎导出 DX11 原版 PS 中组合使用 `IniParams` 控制贴图 `_ST` UV 重映射、单通道遮罩旁路、原始贴图采样通道混色及 `SV_Target0` 尾声调色的 Mod。

---

### KB-082：多发型/配件切换 Mod 合一型 `DRAW_TYPE` 段漏建 PreSkin、纯原版拓扑顶点变形段漏建 PreSkin 与条件几何纯隐藏分支退化为空分支致头发跨拓扑拉丝

- **实机症状**：
  - 艾尔妲 `艾尔妲_(韩).zip`（`a2a95c`，`Eldreda_Formal_Dress_Hair.ini`）启用默认 Augusta 发型（`$hsrc == 0`）时：① 原版双角位置偏低陷进新发型头顶，且缺少 Augusta 发影；② 修复双角与发影 PreSkin 后，头后与肩部仍拖出大片**银白色拉伸爆裂三角面**（而 `Shift + ↑` 切到 Eldreda 发型 `$hsrc >= 1` 时无拉丝）。
- **取证与排查过程**：
  1. 审计 `Eldreda_Formal_Dress_Hair.ini` 全部段结构发现两类非常规 PreSkin 声明：
     - `[TextureOverrideAugHairShadowBlend]`（`97180b56` -> `Part4` `8d245267`）未拆独立的 IB 段，而是在同一个段内用 `if DRAW_TYPE == 2 || DRAW_TYPE == 4 { vb1=...; vb2=...; ib=...; drawindexed=11517,0,0 } elif DRAW_TYPE == 1 { vb0=...; vb2=...; draw=2037,0 }` 同时完成蒙皮生产与索引绘制；
     - `[TextureOverrideAugEldHornsBlend]`（`4397cbe0` -> `角` `be6e500b`）仅有 `DRAW_TYPE == 1` 替换 `1,663` 顶点（将双角整体抬高适配新发型高度），完全不替换 `ib`（直接复用游戏原版 `4,908` 索引拓扑）。
  2. 进一步检查重转后的 `port_v2.ini` 全部 `if / elif / else` 分支，精准抓获仅有的 2 处空分支：
     - `[TextureOverride_Legs_LegsB_5Draw]`（`baf88643`, `first_index = 33363, count = 7044`）中 `if $ns_EldredaFormalDressHair_hsrc == 0` 分支体为空；
     - `[TextureOverride_HairDecorX_HairDecorXA_6Draw]`（`962edc10`）中 `else` 分支体为空。
  3. 还原拉丝机理：`$hsrc == 0` 时 `[CommandList_PreSkin_Legs]` 已将 `Resource_Legs_SkinnedOut` 写为 Augusta 头发的 `30,861` 顶点拓扑，但第二子网格 `LegsB_5Draw` 命中空的 `if $hsrc == 0` 分支未执行 `handling = skip`，导致引擎用**原版 Eldreda `HairB` 的 `7,044` 个旧索引**去连接 **Augusta 头发的 `30,861` 顶点缓冲**并复用刚刷入的银发材质，直接拉出跨头肩巨型银色三角面。
- **根本原因**：
  1. `V4SemanticAnalyzer` 对含 `ib =` + `drawindexed` 的段直接 `continue` 归入 `ibDraws`，漏提取同段 `DRAW_TYPE == 1` 的 PreSkin 角色，且 `DrawLoweringPass.LowerIfChain` 未剪枝折叠为 `0` 的 `DRAW_TYPE == 1` 分支；
  2. `Dx11ProfileMatcher` / `PreSkinPlanAssemblyPass` 原先仅从已匹配 `DrawPlans` 驱动建立 `PreSkin`，忽略了无替换 `ib`、仅变形原版拓扑的独立 `VbOverride`；
  3. `ConditionalGeometryDraw` 为保留未覆盖分支的原版回退语义而省略了顶层 `handling = skip`（改为在 `ResourceBindOp("ib")` 上前置注入 `handling = skip`），但 `DrawLoweringPass.HeaderDropKeyRegex` 无条件剥离了所有层级的 `handling = skip`，导致不含 `ib =` 绑定的**纯条件隐藏分支**被抽空为无操作分支。
- **通用修复方案**：
  - **合一型 VB+IB 与独立原版拓扑 PreSkin**（`V4SemanticAnalyzer.cs`、`Dx11ModFrontend.cs`、`Dx11ProfileMatcher.cs`、`PreSkinPlanAssemblyPass.cs`）：允许含 `DRAW_TYPE == 1` + `vb0` + `vb2` 的段同时注册 `vbOverrides` 与 `ibDraws`；在 `PreSkinPlanAssemblyPass` 自动为无自定义 `ib` 但匹配到角色部位 `KnownDx11VbHashes` 且顶点数吻合 `OriginalVertexCount` 的独立 `VbOverride` 生成单次 PreSkin（自动选择 4B 1-bone 或 32B 4-bone CS 并保留外层条件守卫）；在 `DrawLoweringPass.LowerIfChain` 自动剪枝 `DRAW_TYPE` 折叠为常假 `0` 的死分支并展开首条常真 `1` 分支。
  - **条件几何纯隐藏分支保留与前置 `vb1` 去重**（`DrawLoweringPass.cs`、`V4DrawEmitter.cs`）：在 `ConditionalGeometryDraw`（`ctx.ConditionalIbPrependedOps != null`）的 `LowerIfChain` 中，凡源分支直接声明了 `handling = skip` 且降低后顶层不含 `ib` 绑定（或已有 `handling = skip`）时，自动在分支首部补回 `handling = skip`；同时在 `V4DrawEmitter.BindOps` 消除条件 `ib` 前置块与同行内联 `vb1` 的重复绑定。
  - **回归单测**：在 `ConverterV4GraphCompilerTests.cs` 新增 `CombinedDrawTypeVbIbAndStandalonePreSkin_EmitsPreSkinForBothAndPrunesDeadDrawType1Branch` 与 `ConditionalGeometryDraw_PreservesPureHideHandlingSkipBranchesWithoutEmptyIfOrElse`（`136/136` 通过，`port_v2.ini` 全文空分支归零，在线热重载实机验收完美）。
- **适用边界**：所有将 `DRAW_TYPE == 1` 与 `DRAW_TYPE == 2|4` 合写在同一 `TextureOverride` 段、对原版配件仅做 `DRAW_TYPE == 1` 顶点位移/缩放而不换 `ib`、或在多分支 `IbDraw` 段中部分分支换 `ib` 绘制而另一部分分支仅 `handling = skip` 隐藏子网格的 DX11 角色 Mod。

### KB-083：经典 XXMI `*StockingMap` / `*GlowMap` / `*WengineFX` 战斗发光遮罩图漏识别致进战斗爆光
- **实机症状**：波可娜 `45c488`（`波可娜-og清凉.7z`）平时显示正常，进战斗触发猎手步态/音擎发光后，腰部、胸口、袖口沿原版衣服轮廓亮出一圈刺眼橙黄色辉光。
- **取证与排查过程**：
  1. 对比 `DISABLED_BACKUP_1767180599.Pulchra.ini` 与 `Pulchra.ini`，确认源包内存在 `[TextureOverridePulchrabodyAStockingMap]`（`99c3b4ac`）与 `[TextureOverridePulchrabodyBStockingMap]`（`5829667c`），指向 `PulchrabodyAStockingMap.dds`（`4096×4096`, `DXGI 99 = BC7_UNORM_SRGB`），但转换产物 `port_v2.ini` 与 `PortTextures\` 中完全缺失该贴图；
  2. 对 `PulchrabodyAStockingMap.dds` 采样 4096 个 BC7 块，4060 块（99.1%）为纯黑（`RGB=0, A=255`），仅 36 块含局部图案——实为作者用来屏蔽原版战斗发光线的发光遮罩图。
- **根本原因**：早期 ZZMI 导出器常将角色第 5 张额外贴图（战斗自发光/音擎特效贴图）命名为 `*StockingMap`。`Dx11ModFrontend.AttachClassicXxmiSiblingTextures` 原正则仅匹配 `Diffuse|NormalMap|LightMap|MaterialMap`，直接丢弃了 `*StockingMap` / `*GlowMap*` / `*GlowGradient` / `*WengineFx*`，导致游戏战斗时继续叠加原版发光贴图。
- **通用修复方案**：
  - 在 `Dx11ModFrontend.cs` 扩展 `siblingRegex` / `dbmtCommentRegex` / `dottedMipRegex` 并新增 `CanonicalizeSiblingSlotKind`，将经典 XXMI 的 `StockingMap`、`GlowMap*`、`GlowGradient`、`WengineFx*` 统一规范化为 `"GlowMap"`（映射至 `Resource\PB\GlowMap` 并打包 DDS），配合 `pb_core.ini` 中的 `BuildGlowMapRoutingBlock`（按 `format` 精确单槽匹配）精准覆盖战斗发光槽位；
  - 回归单测：`V4Phase3DrawLoweringAndControlFlowTests.ClassicXxmiStockingMap_MapsToSharedPbGlowMapAndPackagesDds`。
- **适用边界**：所有通过经典 XXMI `[TextureOverride*StockingMap|GlowMap*|GlowGradient|WengineFx*]` + `this = Resource*` 挂载第 5 张战斗发光/音擎遮罩贴图的 DX11 角色 Mod。

### KB-084：2:1 长方形角色贴图在战斗 8 槽位反虚化布局下被 `pb_core.ini` `width == height` 误杀致材质错位
- **实机症状**：格莉丝 `99786e`（`Grace_Comfortable_2.0.7z`）在战斗/训练场状态下肚皮皮肤呈现明显像素块与异常光照质感。
- **取证与排查过程**：
  1. 解码采样 `GraceBodyALightMap.dds`、`GraceBodyAMaterialMap.dds`、`GraceBodyANormalMap.dds`（均为 `4096×2048` 2:1 长方形 DXT1），确认像素通道完全符合绝区零规范、无槽位互反；
  2. 核查 `Dx12ModService.cs` 的 `pb_core.ini` 模板，发现在战斗 8 槽位反虚化布局（`ps-t5` 反虚化 fmt 99、`ps-t6` LightMap、`ps-t7` MaterialMap）中，判定 `$pb_censor = 1` 的条件写死了 `ps-t7->width == ps-t7->height`。
- **根本原因**：格莉丝原版 `BodyA` 贴图为 `2048×1024`（`width != height`），导致 `ps-t7->width == ps-t7->height` 恒为假、`$pb_censor` 误判为 `0`；`LightMap` 被错写到 `ps-t5`（反虚化槽位），`MaterialMap`（R=255）被错写到 `ps-t6`（真实 `LightMap` 槽位），真实 `MaterialMap`（`ps-t7`）未被替换，从而将 DXT1 压缩块在光滑皮肤上成倍放大。同类 `width == height` 守卫在 `pb_core.ini` 中共存在 9 处（含 `BuildGlowMapRoutingBlock`）。
- **通用修复方案**：
  - 在 `Dx12ModService.cs` 引入 `CharTexDimGuard(slot)`，将 `pb_core.ini` 全部角色贴图尺寸守卫统一放宽为 `width >= 64 && height >= 64 && (w == h || w == h * 2 || h == w * 2)`，放行 1:1 / 2:1 / 1:2 角色贴图的同时继续严格拦截 16:9 屏幕 RT 与 LUT；
  - 回归单测：`V4Phase3DrawLoweringAndControlFlowTests.PbCoreIni_Allows2To1NonSquareCharacterTextures_ForCensorDetection`。
- **适用边界**：所有使用 2:1 或 1:2 非正方形 UV 贴图（如 `2048×1024`、`4096×2048`、`1024×512`）的绝区零角色部件。

### KB-085：同角色多皮肤合一与跨角色多形态合集 Mod 丢失副皮肤/副角色及跨目标误撞（Multi-Target Composite）
- **实机症状**：耀嘉音 `f2051f`（`Astra_Yao_-_Luxurious_Seduction_(QD).7z`，原皮+水晶灯下时装合一）转换后仅原皮 `Body`/`Legs` 生效，时装全部丢失且连双皮共用的 `Hair` 也消失并报 56 根骨骼越界；跨三角色合集 `大中小挽昼 (3in1).zip`（艾尔妲+德蕾琪娜+林德薇恩）仅命中林德薇恩 4 个网格，跳过其余两角色 6 个网格。
- **取证与排查过程**：
  1. 核查 `profiles/astra-yao.json` 与源包 4 份 `*Blend.buf`，确认 `AstraBodyBlend.buf`（`max_bone=195`）精确对应 `水晶灯下 / Body`（196 骨，`dx11Ib=02d8a2cb`），`AstraHairBlend.buf`（`max_bone=55`）精确对应共用 `Hair`（56 骨），全包 0 越界；
  2. `Dx11ProfileMatcher.Match` 仅选最高分单皮肤 `default`，未命中的时装 `02d8a2cb` 在 `default` 下走模糊兜底误撞 `Hair`，其 `max_bone=195` 触发越界保护将整块 `Hair` 连带跳过。
- **根本原因**：① 缺少跨皮肤/跨角色精确 IB 哈希互斥保护，允许他皮/他角色 IB 在主皮肤走非精确兜底误撞；② 转换器原先仅支持单 `(Profile, Skin)` 匹配，无法在同一输出包内同时编排多套皮肤或多个角色。
- **通用修复方案**：
  - 在 `Dx11ConverterIr.cs` 新增 `MatchedSkinTarget`、`AdditionalTargets` 与 `PrimarySkinDx12IbHashes`；
  - 在 `Dx11ProfileMatcher.cs` 预建全局精确 IB 归属表 `exactIbOwners` 阻断跨目标误撞；在主皮肤匹配后自动执行 **Multi-Target Composite** 附加目标收编（优先同角色其他皮肤、其次其他角色皮肤，严格要求 `KnownDx11Hashes` 精确命中、按 `Dx12IbHash` 去重、跨角色至少命中 1 个真实网格、重名 `PartId` 自动纯 ASCII 消歧为 `S2_Body` / `<charId>_Body`、合并去重 `ShaderFilters`）；
  - `CollectLearnedMappings` 限定仅回写主皮肤 `Dx12IbHash` 杜绝跨皮肤/跨角色哈希学习污染，同时过滤已覆盖资源的 `_1024` 冗余未匹配告警；
  - 回归单测：`V4Phase3DrawLoweringAndControlFlowTests.MultiTargetComposite_DualSkinAndCrossCharacter_NoCollisionOrLearnPollution`。
- **适用边界**：所有单包集成同角色多套官方皮肤（原皮+付费时装）或跨角色多形态合集（如挽昼 艾尔妲+德蕾琪娜+林德薇恩 3in1）的 DX11 Mod。

### KB-086：自包含 `ZZMS`（MergedSkeleton v2）合并骨架 Mod 漏建 `PreSkin` 致全头/全身爆模拉丝
- **实机症状**：知更鸟 `robin_honmei_knit_free_version.zip` 转换导入后，角色面部正常，但头发和整个身体炸裂出巨型拉伸三角面。
- **取证与排查过程**：
  1. `pbmm convert check` 告警显示 `Hair`（`130fe8a9`）与 `Body`（`e7d37ae7`）均「未关联到新的 Position/Blend 顶点流」，同时 `CustomShaderZZMS_Import/Record/Match/Gather` 被当成不兼容引擎耦合特效剥离；
  2. 拆包分析 `robin.ini` 与 `Shaders/MergedSkeleton_Palette.hlsl` / `MergedSkeleton_Skin.hlsl` / `Blend.buf`：
     - `[ResourceZZMS_Components]` 以每组 8 个 `uint` 定义 5 组共 331 个合并骨骼槽位及 `(parent, anchor_parent, anchor_self)` 空间对齐锚点；
     - `Hair`（`0d02423a`）把常规 `vb0`/`vb2`/`draw = 8108, 0` 封装在 `[CommandListZZMS_Skin_130fe8a9]`（`$zzms_table = 3`, `199+66`）；
     - `Body`（`4a39cf87`, 117,526 顶点）在 `Blend.buf` 中同时引用自身骨骼（`0..186` 中 103 根）和 `Hair` 骨骼（`199..264` 中 4 根，`max_bone = 219 > 187`），推迟到 Draw 期通过 `CommandListZZMS_SkinNow_e7d37ae7` 做 4-bone LBS 蒙皮。
- **根本原因**：KB-079 仅识别依赖外部 `namespace = MergedSkeleton` / `Character` / `Game\UsePalette` 的旧版合并骨架框架，未识别自包含 `ZZMS`（MergedSkeleton v2）协议，导致 `Hair` 和 `Body` 均未建立 DX12 `PreSkin`，GPU 用 117,526 顶点的新 IB 跨拓扑索引原版数千顶点的 VB0，引发整身爆模拉丝。
- **通用修复方案**：
  - **新增通用锚点合并调色板着色器**（`bundled-skills/port-dx12-mods/shaders/generic_zzms_palette_assemble_dx12.{hlsl,cso}`，已签名 SM 6.0 DXIL）：复用 8 槽相干环供骨捕获（`generic_dx12_palette_to_merged_skeleton_dx12.cso`）与源包 `[ResourceZZMS_Components]`，按 `E(parent <- child) = Pool[anchor_parent] * inverse(Pool[anchor_self])` 完成跨部位锚点对齐并单次 `dispatch = 1, 1, 1` 输出列主序 `RWStructuredBuffer<Bone64>` 合并调色板；
  - **Pass 0b 识别与降级**（`ZzmiExternalFrameworkPass.cs`、`ModExecutionGraph.cs`）：新增 `TryApplySelfContainedZzms`，解析 `ResourceZZMS_Components` 注册供骨方、展开内联型 `CommandListZZMS_Skin_*`、从 `ResourceZZMS_SkinPosition/Blend/Params_*` 为延迟蒙皮目标合成 `vb0`/`vb2`/`draw`、并剥离 DX11 专用 `ZZMS` 延迟壳段与 `PoolZZMS_Out_*` 交换语句；
  - **PreSkin 组装与发射**（`PreSkinPlanAssemblyPass.cs`、`V4PreSkinEmitter.cs`、`V4CompiledPlan.cs`、`Dx11ProfileMatcher.cs`）：透传合并骨骼上限防 187 骨越界拦截，通过 `PaletteResourceOverride` 将合并 `Bone64` 调色板直接喂给现成 `generic_lbs_skin_dx12.cso`；
  - **回归单测**：`V4ZzmiMergedSkeletonTests.SelfContainedZzms_MergedSkeletonV2_AssemblesAnchoredPaletteAndSkinsBodyAndHair` 及 `GenericBridgeShaders_ExistInBundledDirectory_AndHaveRetailSignedSm6Dxil`（全量 `492/492` 通过）。
- **适用边界**：所有采用新一代自包含 `ZZMS`（`ResourceZZMS_Components` + `CommandListZZMS_Skin_*` + `Shaders/MergedSkeleton_*.hlsl`）合并骨架导出的 DX11 角色 Mod。

### KB-087：ReShade + DLSS 5 NR / RenoDX 与 Project Bunny `d3d12.dll` 共存启动竞态、`0xc0000005` 与死锁
- **实机症状**：
  - 隔离目录加载 `ReShade64.dll` 报 `ERROR_DLL_INIT_FAILED (1114)`；
  - 改名加载后出现交叉 COM 层导致全部 3D Mod 失效或创建 SwapChain 时崩溃；
  - 修复启动竞态后，进城触发 DLSS 5 NR（`v16.0.0-beta.15`）在 `nr_step=game/guides_copy` 阶段先后于 `d3d12core.dll+0x232f36`（`ResourceBarrier`）与 `nvwgf2umx.dll+0x85b557`（`depth_adopted` 拷贝型深度图）触发 `0xc0000005`，SEH 捕获后未释放 `inside=1` 锁导致 `ResizeBuffers` 永久卡死。
- **取证与排查过程**：
  1. 查阅 ReShade `dll_main.cpp`：名为 `ReShade64.dll` 时 `default_base_to_target_executable_path=true`，游戏根目录无 `ReShade.ini` 直接返回 `FALSE`；改名为 `ReShade64.asi` 后 `is_asi=true`，基路径锁定为自身所在隔离目录。
  2. 独立探针与 `d3d12_log.txt` 确认：`D3D12ProxyRuntime::Initialize()` 在 `DX12Runtime::Initialize()` 之前就执行 `gDeferredInitPending.store(false)`，使工作线程并发执行 `DXGIHooks::Install()`，导致 ReShade 挂在 `PB_FactoryWrapper` 外层而 `PB_DeviceWrapper` 在 ReShade 外层（X 形交叉层次）。
  3. 对 `dlss5-nr.addon64` 反汇编 `0x1ee220` 与 `0xde5654` 发现：ReShade 生态通用解包 GUID 为 `IID_UnwrappedObject`（`{7F2C9A11-3B4E-4D6A-812F-5E9CD37A1B42}`），但因 ReShade 本身**从不包装 `ID3D12Resource`**，`dlss5-nr` 从 `NVSDK_NGX_Parameter` 读取 `Output` / `Depth` / `MotionVectors` 时不会调用 `QueryInterface(IID_UnwrappedObject)`，直接把 `PB::ResourceWrapper*` 送入原生 `ID3D12GraphicsCommandList::ResourceBarrier`；且《绝区零》传给 DLSS 的 `Depth` 为 `Flags=NONE` 的纯 GPU 拷贝深度图，仅放行 `RT|DS|UAV` 仍会漏网。
- **根本原因**：① ReShade `.dll` vs `.asi` 基路径规则；② `D3D12Proxy` 延迟初始化标志过早清零引发的钩子顺序竞态；③ 外挂图形中间件（ReShade / DLSS 5 NR / RenoDX / OptiScaler）在 NGX/Streamline 钩子中默认所有 GPU `ID3D12Resource*` 均未包装，而 Project Bunny 原先无条件用 `ResourceWrapper` 包装了全部纹理。
- **通用修复方案**（运行时 Commit `ace4ffd` + 管理器 Commit `82275ba`）：
  - **隔离托管命名**（`Dlss5OrchestratorService.cs`）：将隔离区 ReShade 入口统一托管为 `ReShade64.asi`，并修复 `OpenZipOrSfxStream` 惰性校验与文件占用异常保护；
  - **消除初始化竞态**（`D3D12Proxy.cpp`）：将 `gDeferredInitPending.store(false)` 后移至 `DX12Runtime::Initialize()` 完成后并在 `EnsureInitialized()` 增加完成态早退，保证 `extra_libraries` 先完成挂钩、`DXGIHooks::Install()` 在外层干净链式接管；
  - **标准解包接口**（`DX12WrapperCore.h` 及 6 份核心包装头）：实现递归 `IID_ReShadeUnwrappedObject`（`{7F2C9A11-3B4E-4D6A-812F-5E9CD37A1B42}`），单跳穿透 ReShade 代理直达底层原生对象；
  - **纯 GPU 纹理原生透传**（`DX12ExtraLibraries.h` / `DX12DeviceWrapper.h`）：新增无锁 `HasLoadedModules()`；当 `extra_libraries` 已加载外部中间件时，`TryWrapResource` 对 `DEFAULT` 堆纯 GPU 纹理（含 `RT/DS/UAV`、拷贝型深度图与 BackBuffer）直接返回原生 `ID3D12Resource*`，所有 Buffer 仍保持完整包装，Project Bunny 全部 `gResourceByPtr` / 静态与动态贴图替换 / F10 热重载链路无缝兼容；
  - **回归测试**：`parity_tests_h8.cpp`（`H8-02`）新增 `IID_ReShadeUnwrappedObject` 与外挂中间件 GPU 纹理原生透传 WARP 测试（`PASS parity-h8-02-ssmt-overlay-language-reshade-swapchain`）。
- **适用边界**：适用于所有通过 `[System] extra_libraries` 与 Project Bunny DX12 运行时共存的 ReShade（含 DLSS 5 NR / RenoDX Add-on）及 OptiScaler / Streamline 图形增强中间件。

### KB-088：自包含 `ZZMS` 走路时帽子与腿部抽搐及 `compute_scope = recording` 跨 CS 误用踩坑
- **实机症状**：知更鸟 `robin_honmei_knit_free_version.zip`（见 **KB-086**）站立静止时完全正常，但角色行走时腿部与帽子高频抽搐。
- **取证与排查过程**：
  1. 核对 `Body` `Blend.buf` 骨骼直方图：主体/腿部绑定 `0..186`（`Body` 自身骨骼），帽子 9,337 顶点跨借 `199/200`（`Hair` 骨骼）；两者同时抽搐证明并非单侧锚点矩阵错误，而是整条 `Body` 蒙皮存在**帧级写冲突 / 1 帧相位滞后**。
  2. 检查生成 `port_v2.ini`：`Resource_Body_SkinnedOut` 与 `Resource_V4_ZZMS_Palette_Body` 均未启用 `compute_scope = command_list`（单缓冲跨帧复用），高帧率/开启 DLSS 帧生成时第 `N+1` 帧蒙皮直接覆盖第 `N` 帧在途缓冲并破坏 `vb0/vb3` 双帧运动向量；同时 `generic_zzms_palette_assemble_dx12.hlsl` 的 `matchedSeq` 在 `Body` 先于 `Hair` 执行时会把 `Body` 自身骨骼（`0..186`）也拖回 `N-1` 帧。
  3. **踩坑记录（关键护栏）**：排查中曾给 `Resource_V4_ZZMS_Palette_Body` 误设 `compute_scope = recording`，按 F10 后立刻触发 `nvlddmkm` Event ID 153（GPU 页错误）。原因在于 `DX12CustomCompute.cpp` 中 `compute_scope = recording` 设置 `publishToLaterDraws = false`，**不会跨相邻的下一个 `CustomShader` 会话发布**，导致 `CustomShader_Body_Skin` 读 `cs-t2` 时拿到未绑定描述符；改用 `compute_scope = command_list`（`publishToLaterDraws = true`）后立即消除崩溃且保持每帧完全隔离。
- **根本原因**：① `ZZMS` 目标的 `SkinnedOut` 与 `ZZMS_Palette` 未走 `compute_scope = command_list + compute_full_write = 1` 池化（失去多帧隔离与 `vb0/vb3` 双帧历史）；② 调色板着色器强制按最老供骨方 `matchedSeq` 回退，把本可 0 延迟取得当帧骨骼的主体也拖慢 1 帧。
- **通用修复方案**（Commit `64cd854`）：
  - **着色器改为各供骨方直取自身最新槽位**（`generic_zzms_palette_assemble_dx12.{hlsl,cso}`）：`Body` 自身骨骼严格 0 帧延迟取当帧 `N`；跨借的 `Hair` 骨骼用同帧 `inv(anchor_self) * bone` 抵消角色行走位移后锚定到 `Body` 当帧 `N` 头部锚点；未初始化供骨方（首帧）安全回退 `IdentityAffine()`；
  - **全链路启用 `compute_scope = command_list`**（`PreSkinPlanAssemblyPass.cs`、`V4PreSkinEmitter.cs`）：对自包含 `ZZMS` 目标设 `UseCommandListScope = true`、`SkeletonSkinGuardExpr = null`，并为 `Resource_V4_ZZMS_Palette_*` 输出 `compute_scope = command_list` + `compute_full_write = 1`；
  - **回归单测**：`V4ZzmiMergedSkeletonTests.SelfContainedZzms_MergedSkeletonV2_AssemblesAnchoredPaletteAndSkinsBodyAndHair` 新增 `compute_scope = command_list` 与 `compute_full_write = 1` 双段断言。
- **适用边界**：所有自包含 `ZZMS`（MergedSkeleton v2）及同类多 `CustomShader` 串联写入并喂给 `cs_preskin_output_resource` 的 V4 蒙皮管线（跨 `CustomShader` 传递临时缓冲务必使用 `compute_scope = command_list`，严禁使用 `compute_scope = recording`）。

### KB-089：IB Draw 段 `copy vb0` + 调用方绑定后蒙皮 `RWBuffer<float>` 形变 CS 提升与 TAA/DLSS 残影防踩坑
- **实机症状**：
  - 林德薇恩 `SunbringerMod(Lindverne)VK.zip` 在 Converter V4 转换校验阶段报 `v3-draw-compute-dispatch` 失败：`3D 绘制段 [TextureOverride_Body_BodyA_1Draw] 直接或间接调用了非瞬态计算着色器 [CustomShader_ns_ini0_1_Tether]`。
  - 排查初期若在 Draw 段采用「双 VB 局部切换（保留 `SkinnedOut` + 独立 `PostMorphOut`，在 Draw 段显式切换 `vb0 = ...; vb3 = ...`）」，进游戏后角色走起路来会出现明显 TAA/DLSS 拖影残影且帧数偏低。
- **取证与排查过程**：
  1. 检查源包 `body/1.ini` 与 `body/Tension.hlsl`：
     - `[TextureOverridebody1Blend]` 为标准 `DRAW_TYPE == 1` 多变体蒙皮（无 `so0`）；
     - `[TextureOverridebody1A]` 中先 `ResourceTetherOriginal = ref vb0`、`ResourceTetherInput = copy vb0`，然后在调用方绑定 `cs-t0/t1/u0` 并 `run = CustomShaderTether`（`Tension.hlsl` 读 `StructuredBuffer<Vertex>` + `Buffer<float> mask`，写 `RWBuffer<float>`，对 `mask == 0` 顶点原样透传），再 `ResourceTetherVB = copy ResourceTetherOutput`，并在 `legs`/`strap` 绘制前后切换 `vb0`。
  2. 核对 `Tension.buf` 全部 97,354 个顶点权重：2,791 个非零权重顶点 100% 仅落在 `legs`（2,145）与 `strap`（646），与其他全部子网格交集为 `0`。
  3. 定位走路残影与掉帧根因：在 Draw 段显式发射 `vb0 = Resource_*; vb3 = Resource_*` 会将**当前帧**顶点缓冲硬绑到 `vb3`（上一帧位置 / Motion Vector 输入），导致走路时运动矢量归零触发 TAA/DLSS 严重拖影；同时使该 Draw 退化出 `IndependentDraw` 缓存快路径，并迫使两个 97,354 顶点缓冲退化为非池化持久缓冲。
- **根本原因**：
  1. `PreSkinChainBuilder.DiscoverAndHoistPostSkinMorphChains` 原先仅识别 `so0` 生产者及 `[CustomShader*]` 内部绑定槽位，漏掉了 IB Draw 段直接 `copy vb0` + 调用方绑定 `cs-t*`/`cs-u*` 的后蒙皮 CS。
  2. `V4PostSkinMorphChain` 桥接层原先硬编码 `R32_UINT` + `generic_u32_to_vb40_dx12.cso`，未按 HLSL 反射 `ReturnType == D3D_RETURN_TYPE_FLOAT (5)` 区分 `RWBuffer<float>` / `Buffer<float>`。
  3. 将后蒙皮 CS 拆成 Draw 段双 VB 显式切换会破坏运行时对 `cs_preskin_output_resource` 的原生双帧 `vb0`/`vb3` 历史管理与 `compute_scope = command_list` 池化复用。
- **通用修复方案**：
  1. **通用 `f32 ↔ vb40` 桥接着色器**：新增零售签名 SM6 着色器 [`generic_f32_to_vb40_dx12.{hlsl,cso}`](file:///d:/ProjectBunny-Test/ModManager/bundled-skills/port-dx12-mods/shaders/generic_f32_to_vb40_dx12.hlsl) 与 [`generic_vb40_to_f32_dx12.{hlsl,cso}`](file:///d:/ProjectBunny-Test/ModManager/bundled-skills/port-dx12-mods/shaders/generic_vb40_to_f32_dx12.hlsl)。
  2. **扩展后蒙皮 CS 识别与槽位注入**（[`PreSkinChainBuilder.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinChainBuilder.cs)）：
     - 同时收集标准 `vb0` 生产者，在非 VB 段的 IB Draw 段支持 `copy vb0` 匹配（按 `dispatch * groupX == VertexCount`、同 INI 与名称前缀打分消歧），并加双护栏（非 VB 段 + 输出确实被 `vb0 =` 消费）防止误抢 `DRAW_TYPE == 1` 的两阶段 `LiveMorph`；
     - 允许调用方绑定 `cs-t*`/`cs-u*` 的 `VertexMorphCompute` 候选进入提升，自动将槽位注入发射的 `[CustomShader*]` 并在 Draw 段精准剥离对应槽位赋值、`copy`/`ref vb0` 临时资源与 `vb0 =` 切换。
  3. **Typed Float 桥接与统一单缓冲池化管线**（[`ModExecutionGraph.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/ModExecutionGraph.cs)、[`V4CompiledPlan.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4CompiledPlan.cs)、[`PreSkinPlanAssemblyPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinPlanAssemblyPass.cs)、[`V4PreSkinEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4PreSkinEmitter.cs)）：
     - 按反射 `ReturnType == 5` 自动选用 `R32_FLOAT` 与 `generic_f32_to_vb40_dx12.cso` / `generic_vb40_to_f32_dx12.cso`；
     - 统一走 `SkinnedRaw` → `PostMorph CS` → `[F32/U32 Bridge]` → `SkinnedOut` 单缓冲池化 PreSkin 链（全部 `compute_scope = command_list` + `compute_full_write = 1`），Draw 段零 `vb0`/`vb3` 覆写，完整保留运行时双帧 `vb3` 运动矢量与满血帧率。
  4. **回归测试**：在 [`ConverterV4GraphCompilerTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs) 新增端到端用例 `V4Converter_HoistsCopyVb0CallerBoundPostSkinFloatCs_IntoPooledPreSkin`（全量 **495 / 495 通过**，0 warnings），实机验证帧率与走路画面完全正常无残影。
- **适用边界**：所有在 IB Draw 段通过 `copy vb0` 读取蒙皮后顶点、以调用方或内部绑定执行自包含 `VertexMorphCompute`（含 `RWBuffer<float>`/`RWBuffer<uint>`/`RWStructuredBuffer` 输出，且未受影响顶点透传）的 DX11 角色 Mod。

### KB-090：原生 DX12 `KatMatcapFX`、Present 2D 动态文本 CS+GS、无尺寸 `RWTexture2D` UAV 与条件 Face PreSkin 全链路根治

- **实机症状**（代表样本：`44b326` 简·漪光夜曲 `janedoe_sensual_rabbit.rar`）：
  1. 转换期因 `$\KatMatcapFX\*` 未解析变量与缺失 `QOS.dds`（`ResourceQOS`）阻断；
  2. 原先 2D 交互菜单 `Text.hlsl`（`FormatText` CS + `DrawText` VS/GS/PS）被剥离导致面板文字全空；放行后一度因 `FormatText` 被误提升进 `PreSkin_Body` 导致身体在 Mod/原版间剧烈闪烁；再之后所有标签均错显最后一行 `Oil Skin 3` 叠加 `UI_Info.txt` 的 `<s=32>/<s=28>/<s=25>` 大字乱码；
  3. 仅刘海（`HairB`）染色生效、后脑（`HairA`）不染色；开启丝袜（`$pantyhose = 1`）后整身变纯黑；
  4. 纹身（`BodyTan`）、肤色（`BodyTan`/`FaceTan`）、乳房调色（`BodyNipple`）全部无效；不开阿黑颜（`$ahegao == 0`）时面妆图标（`Face1`/`Face2`）无效；
  5. 肤色/纹身/乳晕调色生效后，同时开启油光与丝袜导致排在 `Skin` 之后绘制的兔女郎服与丝袜贴图错乱（全部沿用肉色 `BodyNipple` 并出现暗褐块，而排在 `Skin` 之前的袖口与大腿皮带正常）。
- **取证与排查过程**：
  1. **原生 `KatMatcapFX` 零 ABI 改动实现**：比对 `KatMatcapFX` 3 层 MatCap（`ps-t122..t127` + `matcap{1|2|3}_{blend|opacity|strength|mask_opacity}`），确认可通过 `pb_core.ini` 的 `scope = caller` 叠加 PS（`shaders\pb_kmc_apply.hlsl`，读 `TEXCOORD0/2/3/4` TBN + `NormalTex(t4)` + `UnityGlobalCB cb0[123..124]` 相机基底 + `IniParams[500..501]`，以 `depth_func = greater_equal` 与 `blend[0] = add one inv_src_alpha` 在 `CommandListRFXDraw` 尾部执行）在 DX12 上完整还原湿身/油光/乳胶/金属/纹身高光。
  2. **2D 动态文本乱码双根因 + UAF 拦截**：
     - 从截图 `Oil Skin 3`（`UI_Oil.txt` 第 16 行）与 `UI_Info.txt` 字节偏移混叠，实锤：① `Resource_TextPos` 为 `type = StructuredBuffer`，但 `DX12ClearNamedComputeBuffer` 的 `defaultWritable` 漏了 `structuredbuffer` 导致 `clear = Resource_TextPos` 静默返回 `false`，`textpos[2..5]` 永久残留；② `DX12ModRunPresentPhase` 把全部 `DrawText` 攒到 `[Present]` 末尾才一次性 `DX12PresentOverlayCompose`，导致每条标签都读到最后一轮 `Resource_Text` 与 `Resource_TextPos`；
     - 审计中进一步发现：在 `ResourceAssignment` 分支若先 `gpu.EnsureExecutor` 再 `flushRecords()`，会触发 `gpu.Flush(true)` 销毁 `mExecutor` 造成 Use-After-Free；同时验证旧版 `publish\runtime\d3d12.dll` 会在启动游戏时被管理器自动覆盖回游戏目录，必须三端哈希同步。
  3. **跨 INI `HairA` 与 `16×16` 黑贴图致全身黑**：
     - `JanedoeSkinHair.ini` 中 `HairA` 省略了 `match_first_index = 0`，被当作无索引段漏收；
     - `CommandListLatex` 绑定了 `16×16` `Black.dds` 与 `Normal.dds`，后续 `SetTextures` 的 `CharTexDimGuard`（要求 `>= 64×64`）将后续皮肤贴图全部拒之门外。
  4. **无尺寸 `RWTexture2D` + BC7 `= copy` 破坏 UAV**：
     - `Body.dds` / `FaceADiffuse.dds` 均为 `2048×2048 BC7_UNORM_SRGB (dxgi=99)`；`ResourceBodyTan`/`FaceTan`/`BodyNipple` 仅声明 `mode = uav` 无宽高并靠 `= copy ResourceBody` 承接尺寸，在 DX12 下直接把目标替换为不可写 BC7 拷贝导致 `TanSkin` 与 `NippleBlend` 的 `cs-u0` 写入全军覆没。
  5. **条件 Face 覆盖被 `hasMatchPreSkinOutput` 误拦截**：
     - `[TextureOverride_Face_FaceA_2Draw]` 外层无条件换面妆贴图、仅在 `if $ahegao` 内换 `vb1/vb2/ib`，但 `DX12ModRuntimeLoad.cpp` 未区分 `if` 嵌套深度，将整段强绑 `hasMatchPreSkinOutput = true`，导致 `$ahegao == 0` 时 `vb0PreSkinProducerTag == 0` 直接拦截面妆。
  6. **`[ResourceKMCSavedT5]` `alias_scope = draw` 致 `ps-t5` 变 `null`**：
     - `Belt` 先执行 `KMCApply` 触发 `BlockIndependentCache()`；随后 `Skin` 的 `KMCApply` 保存 `Resource\PB\KMCSavedT5 = ref ps-t5` 时走 `TryAssignTexture` 写入全局表，恢复 `ps-t5 = ref Resource\PB\KMCSavedT5` 时因 `[ResourceKMCSavedT5]` 误带 `alias_scope = draw` 被 `ResolveLocalResourceAlias` 解成 `null`，清零 `ps-t5` 导致 `Bunny`/`Pantyhose`/`Rope`/`Shoe` 全部卡死在 `SetTextures` 的 `if ps-t5->width > 0` 而沿用 `BodyNipple`。
  7. **实机 `skin-probe` 核验鞋跟双刀**：`pbmm skin-probe` 实锤简脚跟红银双刀为 `9a1ec92b`（DX11 `602c545a`，4050 索引 × 2），即战斗双刀武器；原版 DX11 `JaneDoeSkinAC.ini` 仅隐藏 `LegAC`（`ca887a07`）与 `ShoeAC`（`f7a304e8`），原版亦未隐藏 `602c545a`。
- **根本原因**：跨 3D 材质叠加插件（`KatMatcapFX`）、Present CS+GS 图形/计算交错屏障、无尺寸 `RWTexture2D` BCn `copy` 语义、条件几何 PreSkin 标签粒度以及 `pb_core.ini` draw-local 别名与槽位守卫边界的综合叠加。
- **通用修复方案**：
  1. **原生 DX12 `KatMatcapFX` 管线**（[`Dx12ModService.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Dx12ModService.cs)、[`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs)、[`LoweredDrawOpPrinter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/LoweredDrawOpPrinter.cs)、[`PreSkinPlanAssemblyPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinPlanAssemblyPass.cs)、[`V4DrawEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs)、[`NamespaceResolver.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Ast/NamespaceResolver.cs)、[`UnsupportedEffectPruner.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/UnsupportedEffectPruner.cs)）：新增 `shaders\pb_kmc_apply.hlsl` 与 `[CustomShaderKMCApply]` / `[CommandListKMC*]` 并挂入 `CommandListRFXDraw`，V4 通用转译 `ps-t122..127` 与 `$\KatMatcapFX\*` 参数；`OffscreenBakeBuilder` 将缺失源文件的 `cs-t*`（如 `ResourceQOS`）改写为 `null`。
  2. **Present 2D 动态文本 CS+GS 与运行时序修复**：
     - V4 侧（[`HlslDx12Shim.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/HlslDx12Shim.cs)、[`HlslSemanticClassifier.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Reflection/HlslSemanticClassifier.cs)、[`V4SemanticAnalyzer.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4SemanticAnalyzer.cs)、[`PresentAndControlFlowPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PresentAndControlFlowPass.cs)、[`V4AssetPackager.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4AssetPackager.cs)、[`PortIniValidator.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/PortIniValidator.cs)）：支持 `topology = point_list`、`o0 = set_viewport bb`、`gs-t*` 槽位与同 `.hlsl` 兄弟 UI 文本 CS 留在 `[Present]`（严禁提升进 `PreSkin`）；多阶段 `.hlsl` CS 校验剔除非 CS `#ifdef` 块。
     - `d3d12.dll` 侧（[`DX12CustomCompute.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12CustomCompute.cpp)、[`DX12PresentCommandLists.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12PresentCommandLists.cpp)）：`DX12ClearNamedComputeBuffer` 将 `structuredbuffer` 纳入 `defaultWritable`；`DX12ModRunPresentPhase` 在 Compute-only 子段、`ClearUav`、Compute 描述符绑定、`ResourceAssignment` GPU 拷贝及 `Dispatch` **之前**（`gpu.EnsureExecutor` 之前）先 `flushRecords()`（中间冲刷 `includeHud = false`），彻底保证 Present 文本 `copy -> clear -> format CS -> draw GS` 严格保序且无 UAF。
  3. **无尺寸 `RWTexture2D` UAV 自动推导**（[`OffscreenBakeBuilder.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/OffscreenBakeBuilder.cs)）：新增 `PromoteDimensionlessUavCopyTargets`，沿 `copy`/`copy_desc` 链静态推导尺寸将 `mode = uav` 资源提升为持久 `RWTexture2D`（`width`/`height`/`mips=1`/`array=1`/`msaa=1`）并移除破坏 UAV 的 `= copy` 语句。
  4. **条件 PreSkin 标签粒度与跨 INI `HairA`**（[`DX12ModRuntimeLoad.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12ModRuntimeLoad.cpp)、[`V4SemanticAnalyzer.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/V4SemanticAnalyzer.cs)、[`Dx11ModFrontend.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/Dx11ModFrontend.cs)）：`collectMatchedTags` 仅对 `ifDepth == 0` 的无条件 IA 替换设置 `hasMatchPreSkinOutput = true`（条件几何段回退至同命名空间 `matchNamespacePreSkinIndex` 守卫）；保留省略 `match_first_index = 0` 的跨 INI 子部件覆盖。
  5. **`pb_core.ini` 槽位保护加固**（[`Dx12ModService.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Dx12ModService.cs)）：移除 `[ResourceKMCSavedT3/T5]`、`[ResourceRFXSavedT3]`、`[ResourceTTLSavedT3]` 的 `alias_scope = draw`；`CharTexDimGuard` 在 `CurrentDiffuse->width > 0` 时允许 `>= 4×4` 贴图；描边启发式增加 `Resource\PB\CurrentDiffuse->width == 0 && ps-t3->format != 28 && ps-t3->format != 29` 防止 `RWTexture2D` 漫反射误入描边分支。
  6. **回归单测**：新增 `DrawLowering_HandlesKatMatcapFxSlotsParamsAndCoreShaders`、`OffscreenBakeBuilder_PromotesDimensionlessUavCopyTargets_AndStripsDestructiveCopies`、`PbCoreIni_SavedSlotResourcesOmitDrawLocalAliasScope_AndOutlineGuardsRespectRwTexture2DAndCurrentDiffuse`、`V4SemanticAnalyzer_PreservesCrossIniSubpartTextureOverride_OmittingMatchFirstIndexZero`（全量 **502 / 502 通过**）。
- **适用边界**：全面覆盖所有使用 `KatMatcapFX`、Present 2D 动态文本（CS+GS）、无尺寸 `mode = uav` 贴图拷贝烘焙以及条件几何+无条件换贴图 Face/部位的 DX11 角色 Mod。

### KB-091：零开销 Tag-Only PreSkin 身份守卫根治 DX12 同索引数 IB 碰撞误删 NPC 脸部 / 串贴图

- **实机症状**（代表样本：`f0ef65` 普罗米娅 `炫目女巫.rar`）：
  - 在 DX12 下启用普罗米娅 Mod 并站到斯科特哨站 NPC 罗兰身旁时，罗兰整张脸部完全消失（仅剩漂浮的灰色头发与空洞颈口），而 DX11 下显示完全正常。
- **取证与排查过程**：
  1. 扫描全量 `profiles/*.json` 的 `dx12IbHash` 碰撞，实锤 `DX12HashIaBufferContentView` 为纯元数据哈希（按字节长与格式），导致任意同索引数网格共享同一 `dx12IbHash`（普罗米娅 `FaceShadow` 与罗兰脸部同为 `7716` 索引 `fdacae0c`；普罗米娅 `Face` 与猫又 `Face` 同为 `10404` 索引 `d553a64f`；类似碰撞广泛存在于 `FaceShadow`/`EyeBrows`/`Part4` 等 30+ 对部位间）。
  2. 检查 `port_v2.ini`：普罗米娅 3D 替换部位（`Body`/`Hair`/`Part3`/`Part4`）均有独立 `PreSkin` 并受单 Draw 的 `vb0PreSkinProducerTag` 隔离；但纯隐藏段 `[TextureOverride_FaceShadow_Skip_1]`（`handling = skip`）与纯贴图段 `[TextureOverride_Face_FaceA/B/C_2PureTex]` 无 `PreSkin`，仅挂了同命名空间活跃度守卫（`matchNamespacePreSkinIndex`），因此当普罗米娅与罗兰同屏时，命名空间为活跃态，`FaceShadow_Skip_1` 命中罗兰 `7716` 索引的脸部并将其彻底跳过。
- **根本原因**：非替换类 `Skip` / `PureTex` 段缺乏逐 Draw 的 `vb0` 身份标识，仅靠命名空间活跃度无法区分同屏中恰好与目标部位同索引数的 NPC 或其他角色网格。
- **通用修复方案**：
  1. **C++ 运行时零开销 Tag-Only PreSkin**（[`DX12ModRuntimeLoad.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12ModRuntimeLoad.cpp)、[`DX12PreSkinRuntime.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12PreSkinRuntime.cpp)、[`DX12IaReplacement.h`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/Hooks/DX12IaReplacement.h)）：
     - 允许 PreSkin `TextureOverride` 仅声明 `cs_preskin_output_resource` 而不设 `cs_preskin_command_list`（`IsComputePreSkinTextureOverride`、`nativePaletteTracking`、`NativePaletteOnlySrvMaskLocked`、稀疏快速路径与主路径均放行）；
     - 新增 `RegisterTagOnlyPreSkinOutput`：不拦截、不替换原版 PreSkin CS，零拷贝零分配，仅以 `resizedResource == nativeU0, stride == 0` 在原 `u0` 上登记 `producerTag`；
     - `RedirectVertexBufferViews` 与 `ReplayActiveVertexBuffers` 识别 `stride == 0` 的恒等标记项，透传 `vb0PreSkinProducerTag` 而不修改 `D3D12_VERTEX_BUFFER_VIEW` 或下发屏障。
  2. **Converter V4 自动发射 Tag-Only 守卫**（[`V4DrawEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs)）：
     - 对所有具备指纹 `PreSkin` 签名（`CsHash` + `T0PositionHash` + `T1BlendHash`/`BoneCount`）且未被主替换 `PreSkin` 或 `ZzmiMergedSkeleton` 供体桩覆盖的 `Skip` / `PureTex` 部位，自动生成 `[Resource_<SafePart>_PreSkinTag]` + `[TextureOverride_PreSkinTag_<SafePart>]`，并在对应 Draw 段附加 `match_preskin_output = Resource_<SafePart>_PreSkinTag`。
  3. **回归单测**：新增 `V4DrawEmitter_EmitsTagOnlyPreSkinAndMatchPreskinOutput_ForNonPreSkinSkipAndPureTexParts`。
- **适用边界**：全面覆盖所有角色 Mod 的 `FaceShadow`/`Face`/`EyeBrows`/披风/发饰等非几何替换 `Skip` 与 `PureTex` 部位（需配套含 Tag-Only PreSkin 支持的 `d3d12.dll`）。

### KB-092：多 IB 合并越界 `drawindexed` 自动截断对齐与挽昼·艾尔妲历史贴图哈希补全

- **实机症状**（代表样本：`8fbaeb` 挽昼·艾尔妲 `bunny_girl_v30.zip`）：
  - V4 转换失败报 `[IR_DRAWINDEXED_OUT_OF_BOUNDS] 多 IB 合并后的 drawindexed(62703, 94341) 超出总索引数 155544`；同时预检提示 `Body` 缺 `ps-t3` 绑定且有 13 个未命中的独立贴图段。
- **取证与排查过程**：
  1. 实测源包缓冲区字节长度：`Meshes/LOD0.31c1e79c-0-Index.buf` 为 `94,341` 索引，`Meshes2/LOD0.31c1e79c-0-Index.buf` 实际仅 `61,203` 索引（`244,812` B，`oob = 0`），但作者在 `deepseek_ini_20261208_e3d120.ini` 手误写为 `drawindexed = 62703, 0, 0`（超长 1,500 索引）。DX11 会把单 IB 尾部越界静默读 0，但 V4 将两个子 IB 拼接为 `155,544` 索引后未截断 `count`，触发越界拦截。
  2. 检查 [`profiles/eldreda.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/eldreda.json)：默认皮肤 `Body` 与 `角` 的 `knownDx11TextureHashes` 均为 `null`，且若误将 `角` 的 `cda3e53c` 填入 `Legs`，会导致 `Legs` 上显式强制的 `1.dds` 被后续独立贴图段覆盖。
- **根本原因**：① `GeometryMergePass.TryPlanSequentialMultiIbMergeAst` 重映射 `drawindexed` 时未按子 IB 实际剩余长度截断，既可能串读相邻子 IB 又会误伤作者手误超长的源包；② 挽昼·艾尔妲默认皮肤指纹缺少历史 DX11 贴图哈希。
- **通用修复方案**：
  1. [`GeometryMergePass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/GeometryMergePass.cs)：`TryPlanSequentialMultiIbMergeAst` 在 `start >= 0 && start < sub.Count && count > 0 && start + count > sub.Count` 时自动截断 `count` 至 `sub.Count - start`（原 `count` 为 3 的倍数时向下对齐 3 索引三角形边界）。
  2. [`profiles/eldreda.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/eldreda.json)：为 `default` 皮肤的 `Body`（`7d7ade56/e25d4ced`、`798adba3`、`acee335a/26d48798`、`e7bc5cdf/4c32d80c`）与 `角`（`cda3e53c/c8f551a1`、`2bf9ac33/0e569668`、`73c8911a/f5a62118`）补齐 `knownDx11TextureHashes` 并同步至 `publish\profiles\` 与 `%LocalAppData%\DX12ModManager\profiles-remote\`。
  3. **回归单测**：新增 `GeometryMergePass_ClampsOobSequentialMultiIbDrawIndexed_ToSubIbLength`（全量 **504 / 504 通过**）。
- **适用边界**：覆盖所有含多 IB 拼接且源 INI `drawindexed` 尾段略超子 IB 长度的 DX11 角色 Mod。

### KB-093：通用反虚化 Mod 致全角色技能残影/虚影实体化（DXIL 因子级三组精准拆分）

- **实机症状**（代表样本：`d4a21f` 仪玄 `yixuanmod_toggle_a0643.7z`、`bb2455` 仪玄 `the_secret_of_master_sorceress_-_yixuan_v2`、`3073aa` 琉音技能虚影）：
  - 启用旧版 DX12 通用反虚化 Mod 后，仪玄普攻残影、琉音放技能分身虚影全部变成完全不透明的实体模型；关闭反虚化 Mod 后，残影立即恢复正常半透明淡出。
- **取证与排查过程**：
  1. 抽取并反汇编 `ShaderCache\` 下实机运行（含大世界贴脸与训练场仪玄普攻战斗）生成的全部 29 个历史与 28 个新编 DXIL dither 像素着色器，定位到绝区零的近距虚化与技能残影淡出共用同一个 4×4 Bayer 阈值比较 `fcmp fast ult float %fade, 0x3FEE1E1E20000000`，而送入比较的 `%fade` 是两个（或三个）因子的乘积：`近距相机淡出因子 × 技能残影/特效淡出因子`。
  2. 旧版 `CensorRemover` 直接把 `br i1 %cond` 改为 `br i1 false`，把两个因子连同 `@shadowPassFragment`（残影阴影）和 `@GBufferPassFragment`（墙体遮挡淡出）全部一刀切禁用。
  3. 逐一反汇编全部实机 `@toonFragment` / `@outlineFragment` 并通过「贴脸特写 + 仪玄普攻残影」双边实测，确认 ZZZ 3.4 角色 dither 着色器严格分为 **3 组互斥形态**（零 hash 硬编码，且需锚定 `fcmp fast ult` 因为 PB 的 `pcre2_substitute` 默认非 `GLOBAL`，而 `@outlineFragment` 先有 `olt` 写 Reactive Mask、后有 `ult` 做真正的 dither discard）：
     - **普通同行 cbuffer（11+ 个，如 `1145bce2`、`1c472eb1`、`4723874a`、`7193c89a`、`07d5a52b`、`ac6a805c`）**：`%fade = fmul fast float %cam(高分量), %ef(低分量)` → **第 1 操作数**为近距因子，**第 2 操作数**为残影因子。若误删第 2 操作数，仪玄普攻残影立刻实体化。
     - **跨两行 cbuffer 脸/脸描边/双眼（4+ 个，如 `2ca5a658`、`5a3a413d`、`8284c97a`、`fe6ff091`、`09d65866`、`26d18d05`、`3ec41676`）**：`%lo = extractvalue %r0, 3`（`.w`）、`%hi = extractvalue %r1, 0`（下一行 `.x`）、`%fade = fmul fast float %hi, %lo` → **第 2 操作数（`%lo`）**为近距因子，**第 1 操作数（`%hi`）**为残影因子。
     - **3 因子深度预通道 / 描边（`3a69ac1de4a49ca3` `RTs=[]`、`b7ffbf65db595ee9`、`a576e2b3cd925aad`）**：`%mid = fmul fast float %cam(cb[139].z), %ef(phi %cb[139].w)` 再 `%fade = fmul fast float %mid, %grad(UV.y渐变)` → 内层 **第 1 操作数（`.z`）**为近距因子，**第 2 操作数（`phi .w`）**为残影因子。若在深度预通道删错第 2 操作数，深度预通道仍会对身体/头发/翅膀打出 50% Bayer 棋盘洞，导致后续 Early-Z 彩色通道全部穿孔虚化（仅不走该通道的脸/眼正常）。
- **根本原因**：旧版反虚化 Mod 粗暴短路整条 Bayer `br i1` 分支而非仅剔除近距相机淡出因子，且三类角色着色器的近距因子在 `fmul` 中的操作数位置各不相同。
- **通用修复方案**：
  - 发布新版通用反虚化工具包 **`ProjectBunny-DX12-CensorRemover-Universal-v2.zip`**（同步更新本地 `mod-7c2af8ba324909a14180\port_v2.ini` 与 [`复盘-DX12通用反虚化与隐藏UID适配经验-20261222.md`](file:///d:/ProjectBunny-Test/ModManager/docs/mod-porting/复盘-DX12通用反虚化与隐藏UID适配经验-20261222.md)），采用 3 组零 hash 硬编码 PCRE2 `[ShaderRegex]`（`ShaderRegexCensorRemover`、`ShaderRegexCensorRemoverFaceEyes`、`ShaderRegexCensorRemover3Factor`），仅命中 `define void @(?:toonFragment|outlineFragment)\(` + `@DITHER_THRESHOLDS`，分别把三类着色器的近距因子替换为 `1.000000e+00`，完整保留技能残影淡出、阴影淡出与场景墙体遮挡淡出。
- **适用边界**：全角色通用的 DX12 反虚化场景（实机验证：仪玄普攻残影正常半透明淡出，角色身体/头发/翅膀/脸/眼近距贴身均无虚化，零告警）。

### KB-094：琉音技能传送门瞬态网格免重启高频连拍建档与 `dx12Vb1Hash` 共享 IB 区分

- **实机症状**（代表样本：`3073aa` 琉音 `琉音-Shortcake-Dialyn_(NSFW).zip`）：
  - 本体可转，但 `Portals/` 下 6 个技能传送门召唤网格全部跳过（技能 Mod 不生效），并伴随 `Body` 未绑定 `ps-t3` 假预警；放技能时分身虚影实体化。
- **取证与排查过程**：
  1. 在训练场无需重启游戏、无需切抓帧模式，以 25 秒高频连拍 `pbmm skin-probe --frames 6`（49 轮自动合并去重）直接利用 `DX12SkinProbe` 内置的 DX11 内容哈希回推，一次性捕获全部 6 个瞬态技能召唤网格。
  2. 实锤发现：`PortalsAMain` (`0fd3db5b`, `t0=8bfea6a9`, `vb1=7a509213`) 与 `PortalsBMain` (`eb18a067`, `t0=95c1cd15`, `vb1=4e0b4271`) 共享 `dx12IbHash = fb79e60e[0+7584]`；`PortalsHeelsA` (`efee9246`, `t0=25975004`, `vb1=9567b1d7`) 与 `PortalsHeelsB` (`1020e6dc`, `t0=8241b636`, `vb1=919e1902`) 共享 `dx12IbHash = 98b395be[0+10365]`；而 `PortalsASub` (`6b3ba1a6`, `+X`) 与 `PortalsBSub` (`831d7c49`, `-X`) 为精确 X 镜像等顶点双胞胎（同为 `1236` 顶点 / `6240` 索引 / `18` 骨 / 同 stride），DX12 元数据哈希全同（`t0=f13fbdf2`、`t1=2ed7a7cc`、`ib=79429fe9`、`vb1=d975d55e`）。
- **根本原因**：站街建档缺失战斗瞬态召唤物指纹；`Face` 缺失贴图哈希 `ad65abbf`；技能虚影实体化同属 `KB-093` 旧版反虚化问题。
- **通用修复方案**：
  1. 在 [`profiles/dialyn.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/dialyn.json) 补齐 `PortalsAMain`、`PortalsBMain`、`PortalsHeelsA`、`PortalsHeelsB`（附精确 `dx12Vb1Hash`，由 `V4DrawEmitter.UsesVb1Match` 自动发射 `match_vb1_hash` 区分共享 IB）及 `Face` 贴图哈希 `ad65abbf`，同步 `publish\profiles\` 与 `%LocalAppData%\DX12ModManager\profiles-remote\`。
  2. 配合 `KB-093` 新版 `ProjectBunny-DX12-CensorRemover-Universal-v2.zip` 根治技能虚影实体化。
- **适用边界**：覆盖所有含琉音技能传送门主体/厚底鞋替换的 Mod；左右等顶点镜像双胞胎巨掌（`PortalsASub`/`PortalsBSub`）需待运行时引入静态 `t0` 缓冲区内容哈希匹配（`match_cs_t0_content_hash`）后再一并支持。

### KB-095：通用 DXBC-Albedo `ShaderRegex` → SM6 Compute 提升 + `MPhysics` 骨骼弹簧物理 + 实时视角 3 节点光学基插值与四波 ETW 性能根治

- **实机症状**（代表样本：`fc6cd2` 挽昼·艾尔妲 `SunbringerMod(Eldreda)_Unfinished_(1).zip`，38.3 万面）：
  - **转换前**：源包包含 137 KB 混淆 DX11 SM5.0 DXBC `[ShaderRegex*]` 丝袜着色器引擎（`StockingsShader.ini`，5 个 `ShaderRegexSheer_*` 段）与 `MPhysics` 胸/臀实时骨骼弹簧物理 CS（`MPhysics.hlsl` + `2.hlsl` 260 骨双布局重写），旧版 V4 将两者剥离/剪枝，进游戏后丝袜完全不显示、胸臀物理失效。
  - **Phase 3 接入实时视角菲涅尔后**：丝袜质感、多款式/色号/破洞与视角渐变全部恢复正常，但 4K 光追开启下实机帧率从关闭 Mod（F6）的 **80 FPS** 暴跌至 **28 FPS**（GPU 仅 44% / 148 W，严重 CPU 阻塞）。
- **取证与排查过程**：
  1. **架构泛化分析**：拆解 `StockingsShader.ini` 与 `MPhysics`，明确所有 DX11 混淆 Albedo `ShaderRegex` 共享同一数学结构：采样原 `t3`（Diffuse）+ Mod 自定义 `ps-tN` 遮罩/纹理 + `IniParams` + 视角标量 $x = |\mathbf{N}\cdot\mathbf{V}|$，对漫反射 Albedo（`o0.rgb`）进行像素级合成；而 `MPhysics` 本质上是保留持久化状态缓冲的多布局 `BonePaletteRewriteCompute`。
  2. **四波实机 ETW + 命名管道性能取证**（RTX 5080, 4K, RT ON, `ZenlessZoneZero.exe`）：
     - **基线（28 FPS，GPU 44% / 148 W）**：`dxcompiler.dll` 占 CPU **19.66%**、`D3DCompiler_47.dll` 占 **0.95%**、`ntdll.dll` 占 **11.21%**；原因包括 `ps_epilogue` 失败无负缓存导致每帧反复反汇编非匹配阴影/深度/描边 PS，以及 `DX12NullGraphicsSrv` 的单槽 `thread_local` 缓存在多 PSO/多槽位 `ps-tN = null` 切换下 100% 穿透（1,735 / 1,735 次栈全命中 `dxcompiler.dll`）。
     - **Wave 1 + Wave 2 后（~60 FPS，GPU 73% / 220 W）**：`dxcompiler.dll` 与 `D3DCompiler_47.dll` 均降至 **0.00%**；ETW 进一步暴露 `d3d12.dll(PB)` #1/#2 热点竟是 `DX12CustomCompute` 每次调度 `CopyGlobals(&globals)` 深拷贝 3,000+ 全局 `std::wstring`，同时 `IndependentDrawCache` 因持久 `RWTexture2D` 不是 `isFileTexture` 而整段回退慢路径。
     - **Wave 3 后（60+ FPS，GPU 83% / 245 W）**：开放持久 `RWTexture2D` 进入 `IndependentDrawCache` 后，`DrawIndexedInstanced` Hook 从 **4.72% 降至 0.93%（-80%）**，`RunTextureOverride` 退出 Top 30，`d3d12.dll(PB)` 降至 **22.56%**（刷新全项目历史最低记录），`Present1` GPU 等待达 **22.23%**，CPU 瓶颈彻底清零，转为纯 GPU 带宽受限。
     - **Wave 4（半分辨率辅助基纹理）后（70+ FPS 实机确认）**：主漫反射 `u0`（`ps-t3`）保持全分辨率以保留网格/花纹/蕾丝锐度，低频视角差分基纹理 `graze`/`face`（`ps_aux0`/`ps_aux1`）在源图 `>= 1024px` 时自动降为 `1/2 × 1/2`（`R11G11B10_FLOAT`），辅助基显存、烘焙 ALU 与 4K 像素着色器纹理带宽直降 **75%**。
- **根本原因**：
  1. **功能侧**：V4 缺少通用 DXBC 汇编 → SM6 Compute 反编译提升器与实时视角光学基插值管线；`BonePaletteRewriteCompute` 未覆盖带持久化状态缓冲的多结构弹簧物理 CS。
  2. **性能侧**：① `DX12DxilPsEpilogue` 缺少失败负缓存且 `DX12ResolveCallerGraphicsPipelineFull` 在 `ps_epilogue` 拒绝时仍走全量 5 阶段反射；② `DX12DirectDrawSrv` 仅 16 槽 FIFO 反射缓存，`DrawSrvRecentRingPlan` 未支持 `hasAuxSrv` 持久镜像缓存；③ `DX12NullGraphicsSrv` 仅 1 槽 TLS 缓存导致跨 PSO/槽位每帧重走 `dxcompiler` 反射；④ `DX12CustomCompute` 每帧每次调度深拷贝 3,000+ 全局变量表；⑤ `IndependentDrawCache` 将持久 `RWTexture2D` 误判为不可缓存临时资源；⑥ `CustomShader_PbAlbedoOptics_*` 未按 `$\PB\pb_is_color_pass == 1` 门控而在阴影/深度/描边 Pass 反复触发。
- **通用修复方案**（零硬编码，双仓库协同）：
  1. **Phase 1 — 通用 DXBC-Albedo 反编译提升器与按需烘焙**（`ModManager`）：
     - 新增 [`DxbcAsmToHlslLifter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Reflection/DxbcAsmToHlslLifter.cs) 与 [`ShaderRegexAlbedoBakePass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/ShaderRegexAlbedoBakePass.cs)，并在 [`ShaderRegexIntentMatcher.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Contracts/ShaderRegexIntentMatcher.cs) 精准识别反照率类 DXBC `ShaderRegex`（排除 Rim/Outline 等非 Albedo 补丁），将任意混淆 DXBC 指令流（含掩码对齐 swizzle、`sample_l`、`movc`、算术与分支，以及新版丝袜引擎中的直接 `${nreg}`/`${vreg}`/`${light}` 3D 向量各向异性光泽运算、动态捕获分量 `.${red}`/`.${green}`/`.${blue}` 与 `Diffuse`+`NormalMap` 混合条件选择块，代表样本补充 `eldredaol_v131.zip`）通用提升为 SM6 Compute HLSL，配合 `cache_on_iniparams` 脏检查按需烘焙至持久 `RWTexture2D`。
  2. **Phase 2 — 泛化 `MPhysics` 骨骼弹簧物理与多变体蒙皮共存**（`ModManager`）：
     - 扩展 [`HlslSemanticClassifier.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Reflection/HlslSemanticClassifier.cs)、[`PreSkinChainBuilder.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinChainBuilder.cs) 与 [`PreSkinPlanAssemblyPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinPlanAssemblyPass.cs)，支持保留持久化状态缓冲的多结构骨骼重写 CS，自动接入原生 PreSkin 调色板并与多形态/双变体蒙皮共存。
  3. **Phase 3 — 100% 通用 3 节点 $\sqrt{|\mathbf{N}\cdot\mathbf{V}|}$ 实时视角光学基插值**（`ModManager` + `d3d12.dll`）：
     - 当提升后的 DXBC 依赖 `N·V` 视角标量时，自动生成 3 节点光学基纹理（`n0=0.08` 掠射角 → `ps_aux0`、`n1=0.55` 中角兜底 → `ps-t3`、`n2=1.00` 正面 → `ps_aux1`，其中 `ps_aux0`/`ps_aux1` 在源图 `>= 1024px` 时采用 `1/2 × 1/2` 分辨率），并在 DX12 运行时通过 `space120` 辅助 SRV（`t0..t3, space120`）+ `ps_epilogue`（`generic_albedo_optics_3node.dxilp`）仅在彩色 Pass（`if $\PB\pb_is_color_pass == 1`）做实时视角平滑插值。
  4. **四波运行时与编译器性能根治**（`D:\ProjectBunny-preskin-pr` + `ModManager`）：
     - [`DX12DxilPsEpilogue.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ShaderTools/DX12DxilPsEpilogue.cpp) & [`DX12ShaderOverrideRuntime.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12ShaderOverrideRuntime.cpp)：`gPsEpilogueCache` 负缓存、拒绝时早退跳过 5 阶段反射、`weakAuxViews` 弱引用，以及在 [`DX12TextureView.h`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/Core/ModState/DX12TextureView.h) / [`DX12LoadedResources.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12LoadedResources.cpp) 新增 `isPersistentRwTexture` 放行持久 `RWTexture2D` 进入 `IndependentDrawCache`。
     - [`DX12NullGraphicsSrv.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12NullGraphicsSrv.cpp)：以按 `(PSO, stage)` 单遍反射的 `gStageBindingsCache` + 64 槽直接映射 TLS 缓存替代单槽缓存。
     - [`DX12DirectDrawSrv.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12DirectDrawSrv.cpp) & [`DX12DrawSrvReplacementUtils.h`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12DrawSrvReplacementUtils.h)：128 槽 TLS + 全局布局缓存，且为 `hasAuxSrv` 启用 `recentPlans` + `dedicatedHeap` 零拷贝持久镜像。
     - [`DX12CustomCompute.cpp`](file:///d:/ProjectBunny-preskin-pr/src/DirectX12/ModRuntime/DX12CustomCompute.cpp)：以 8 KB 栈缓冲 + `CopyFastIniParams` 替代每帧深拷贝 3,000+ 字符串的 `CopyGlobals`。
     - [`V4DrawEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs) / [`Dx12ModService.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Dx12ModService.cs) / [`PortIniValidator.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/PortIniValidator.cs)：新增共享变量 `$\PB\pb_is_color_pass` 门控 `CustomShader_PbAlbedoOptics_*`。
  5. **回归验证**：
     - `ModManager` 新增 [`V4DxbcAlbedoLifterTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4DxbcAlbedoLifterTests.cs)（5 项）与 [`V4BonePhysicsRewriteTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4BonePhysicsRewriteTests.cs)（1 项），全量 **`dotnet test` 510 / 510 通过**。
     - `d3d12.dll` 通过 **`H7-37` + 全套 6/6 WARP GPU 审计**，实机热重载验收画质、物理、热键与 **70+ FPS** 帧率全部达标。
- **适用边界**：通用覆盖所有改写漫反射 Albedo（含视角菲涅尔、色号、花纹、破洞与参数动画）的 DX11 SM5.0 DXBC `ShaderRegex` 丝袜/服装引擎，以及任意基于骨骼调色板重写与持久化状态缓冲的实时弹簧物理 CS；改写非 Albedo MRT（如自定义光照模型、屏幕空间后处理或非标准 GBuffer 结构）的 DXBC `ShaderRegex` 仍按安全边界降级处理。

> **前向演进提示（KB-096）**：自 `v3.2.0` 起，**KB-096** 的 `PB_DXIL_INLINE_V2` 像素级 1:1 实时 DXIL SESE 内联 `ShaderRegex` 引擎已取代本条的离屏 3 节点光学基烘焙成为**主路径**；当辅助槽位超出 16 槽或遇到不支持内联的指令形态时，仍自动回退至本条的离屏 Compute 烘焙管线作为兜底。

### KB-096：`PB_DXIL_INLINE_V2` 像素级 1:1 实时 DXIL SESE 子控制流图内联 `ShaderRegex` 引擎、16 槽 `space120` `ps_aux_slots` 动态直通与 ZZZ 3.4 描边目录扩展

- **实机症状 / 需求动机**（代表样本：`eldredaol_v131.zip` 34 次方各向异性油光丝袜 + `fc6cd2` 10 贴图 `t72..t84` 屏幕空间 `ddx/ddy` 接缝边缘光 + RabbitFX 发光纹身协同）：
  - **KB-095** 的离屏 3 节点 `RWTexture2D` 光学基烘焙能够高效还原视角菲涅尔丝袜，但面对强依赖主像素着色器实时状态的复杂 `ShaderRegex`（如 34 次方各向异性油光高光、10 贴图 `t72..t84` 屏幕空间 `ddx/ddy` 导数驱动的接缝边缘光、多 MRT `o2.w` 写入、Outline 独立描边注入及 RabbitFX 镂空/发光纹身协同），离屏烘焙无法做到像素级 1:1 等价。
- **根本原因**：
  1. **编译器侧**：缺乏将 DXBC `Toon` / `Rim` / `MRT o2.w` / `Outline` 多阶段 `ShaderRegex` 统一提升为遵守严格 ABI 契约的 SM6 `ps_6_0` 内联帮助阶段（`.dxilp` manifest），且 RabbitFX 宿主路径在 `color_pass` 内联 `CustomShader` 上缺少深度预通（`RFXCutoutPrepass`）与发光后通（`RFXGlowPostpass`）封装。
  2. **运行时侧**：缺乏在原版游戏零售 DXIL 像素着色器的单入单出（SESE）子控制流图位置上执行零重烘焙、像素级精确内联拼接的编译器，以及多槽位（最多 16 个 `t70..t119`）高槽辅助贴图直通 ABI（`space120` `ps_aux_slots` + Root CBV `b0, space120`）。
  3. **目录与守卫侧**：ZZZ 3.4 新增多款角色描边 PS 未收录进全局目录 `shader-catalog.json`，且 `pb_core.ini` 需放行浮点漫反射格式 `format == 10`（`R16G16B16A16_FLOAT`）以兼容 HDR/线性中间贴图路由。
- **通用修复方案**（`ModManager` `v3.2.0` + `d3d12.dll` 协同）：
  1. **多阶段 DXBC → `PB_DXIL_INLINE_V2` SM6 提升器（`ModManager`）**：
     - 新增 [`DxbcAsmToHlslLifter.InlinePs.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Reflection/DxbcAsmToHlslLifter.InlinePs.cs)：将 `AlbedoSurfaceBakeInjection`（拆分 `toon_albedo` / `toon_cel_shade` / `toon_paint`）、`toon_rim`、`toon_mrt_o2w` 与 `outline_main` 提升为严格遵守 `PB_DXIL_INLINE_V2` ABI 的 SM6 `ps_6_0` DXIL 帮助阶段（上限 16 个 `t70..t119` 辅助纹理映射至 `pb_aux0..pb_aux15 : register(t*, space120)`，携带最多 3 个 `float4` 跨阶段量，并通过 `cbuffer PbIniParams : register(b0, space120) { float4 pb_ini[512]; }` 读取 `IniParams`）。
     - 新增 [`ShaderRegexInlinePsPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/ShaderRegexInlinePsPass.cs)：在 `ShaderRegexAlbedoBakePass` 之前运行，按高槽位 2D 纹理集合聚类 `Toon` 与伴随 `Rim`/`O2W`/`Outline` 变体，生成 `.dxilp` manifest 与 `ps_aux_slots` 动态直通清单；任何未通过内联条件的分组（如辅助槽位 > 16）自动无损回退至 **KB-095** 离屏 Compute 烘焙。
  2. **RabbitFX 协同重写（`ModManager`）**：
     - 在 [`V4DrawEmitter.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs) 新增 `RewriteOpsForInlinePsRabbitFx`：当内联 PS 颜色 Pass Wrapper 的回退 `else` 分支为 `RfxDrawOp` 时，自动生成 `*_Cutout`（`depth_func = equal` / `depth_write_mask = zero`）副本，并将颜色 Pass 内联 `CustomShader` 封装进 `RFXCutoutPrepass` → 条件切换 `Cutout`/主内联 CS → `RFXGlowPostpass`，实现实时丝袜/边缘光与 RabbitFX 发光纹身的像素级共存。
  3. **六锚点 SESE 子控制流图内联拼接器（`d3d12.dll`）**：
     - 在运行时 `DX12DxilInlineSplicer.cpp` 实现六锚点单入单出（SESE）子控制流图实时 DXIL 内联拼接与 16 槽 `space120` `ps_aux_slots` 动态直通，保留原版像素着色器的实时 `ddx/ddy`、法线、光照、视角向量与延迟管线 MRT 语义，零离屏拷贝开销。
  4. **ZZZ 3.4 描边目录扩展与 `format == 10` 守卫（`ModManager`）**：
     - [`profiles/shader-catalog.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/shader-catalog.json) 扩展至 **26 个全局 PS 过滤器**（`charMainColor` 5 + `charOutline` 14 + `faceMainColor` 5 + `faceOutline` 2），覆盖 ZZZ 3.4 新增描边着色器；
     - [`Dx12ModService.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Dx12ModService.cs) 在 `pb_core.ini` 漫反射与颜色通道守卫中新增 `format == 10`（`R16G16B16A16_FLOAT`）支持。
  5. **回归验证**：
     - `ModManager` Core Release 全量单测 **`522 / 522` 通过**；
     - `d3d12.dll` 通过 WARP **`H7-38a/b` PASS**。
- **适用边界**：通用覆盖引用 `t70..t119`（≤16 张 2D 纹理）的 DX11 SM5.0 DXBC `ShaderRegex` 实时 `Toon` / `Rim` / `o2.w` / `Outline` 注入及与 RabbitFX 的协同；超过 16 个辅助槽位或未满足内联契约的变体自动回退至 **KB-095** 离屏烘焙。

### KB-097：Converter V4 两级可选自动贴图压缩引擎（`Off` / `Balanced` / `Compact`）

- **实机症状 / 需求动机**：
  - 社区部分 4K/8K 角色 Mod 打包了大量超大 8K 贴图或未压缩 RGBA8 DDS / 超大 PNG，在 4K 实机与多 Mod 同屏场景下显著推高显存占用与纹理带宽；但若对所有贴图无差别降采样重编码，会严重破坏 2D UI/菜单清晰度、Compute Shader 锁维贴图布局、16-bit 精密数据贴图及 PNG 的 sRGB/Linear 色彩空间。
- **通用修复方案**（`ModManager` `v3.2.0`）：
  1. **三档可选配置（默认 `Off` 无损透传）**：
     - 桌面端「设置与诊断」提供 **`Off`（默认关闭） / `Balanced`（均衡，4K 上限） / `Compact`（紧凑，面部 4K + 其余 3D 贴图 2K 非对称上限）** 下拉选项；
     - CLI `pbmm config set` 与 `pbmm convert run` 支持 `--texture-compression off|balanced|compact`。
  2. **Tier 1 纯 C# 无损 Mip-0 剥离**：
     - 新增 [`DdsHeaderCodec.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/DdsHeaderCodec.cs)：零外部依赖解析 DDS/DX10 头部与 PNG 尺寸；对已压缩且带 Mipmap 链的超大 2D DDS，直接无损剥离顶层 Mip-0（零像素重编码、瞬时完成）。
  3. **Tier 2 内置 `texconv.exe` 并行 GPU DirectCompute BC7 重编码**：
     - [`V4TextureOptimizer.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/V4TextureOptimizer.cs) 调度随包内置的 `publish\runtime\texconv.exe` 对未压缩 DDS 与符合阈值的 PNG 进行并行 BC7 + Mipmap 编码，并按 `SHA256 + 策略` 去重缓存；任何不支持格式、缺少工具或输出体积未缩小的情况均安全回退原图，保证零转换失败。
  4. **语义级安全护栏（`TextureSemanticAnalyzer.cs`）**：
     - 新增 [`TextureSemanticAnalyzer.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Emit/TextureSemanticAnalyzer.cs)：
       - **2D UI 硬豁免**：自动豁免所有 2D UI、`[Present]`、字体与交互菜单贴图；
       - **`cs-t*` 与拷贝源锁维**：凡被 Compute Shader `cs-t*` 绑定或作为 `copy`/`copy_desc` 烘焙源的贴图一律锁定原始维度；
       - **16-bit 精密贴图保留**：仅对块压缩或未压缩 RGBA 类 2D 贴图执行策略，保留 `R16G16B16A16_FLOAT` 等高精度数据格式；
       - **PNG sRGB/Linear 槽位严格隔离**：依据语义角色（`Diffuse`/`FaceDiffuse`/`GlowMap` → sRGB；`NormalMap`/`LightMap`/`MaterialMap`/`FxMask` → Linear）决定色彩空间；未知角色拒绝猜测、直接原样保留。
- **适用边界**：默认关闭（`Off`），仅在用户显式启用 `Balanced` 或 `Compact` 时生效；不影响任何 2D UI/字体包及未超过阈值的常规 BC7 贴图。

### KB-098：外部共享物理库 `KatJiggerPhysic` 内置自动合成与引用提升、多寄存器 10+ 通道 `ShapeKey` 精确映射及 `KMCClear`/`KMCDraw` 边界加固

- **实机症状**（代表样本：菲欧妮·蕾法爱菈 `Phoenix Midnight 1.1` `phoenix_b667f.zip`，GameBanana `#732787`）：
  1. 直接转换原包失败，报 12 个 `v3-unresolved-namespace-var`（`$\KatJiggerPhysic\spring*`）与 1 个 `v3-skip-missing-draw`（`[TextureOverride_Face_FaceA_1Draw]`）；
  2. 手工将外部 `KatJiggerPhysic` 目录合入后，产出的 `port_v2.ini` 中胸/臀步态弹簧物理在 DX12 下恒不触发，`MPhysics/*.buf` 未随包拷入，且 10 个身材滑条中的 `Big_Breast / Small_Breast / ASS / Waist_Corset` 被错绑为乳头与孕肚变量、`PREGNANT.buf` 丢失。
- **根本原因**：
  1. `KatJiggerPhysic`（底层即 64 槽共享 `MPhysicsEngine`）要求角色作者不得在角色包内重复打包库文件，仅随包提供 `MPhysics/*.{config,centroids,hull_leg}.buf`；同时 `PreSkinChainBuilder.TryStaticFoldVsT0Condition` 仅折叠数字字面量 `vs-t0->size >= \d+`（未覆盖变量 `vs-t0->size >= $minSize`，在 DX12 Compute PreSkin 下 `vs-t0->size == 0` 恒假），且 `ScanDrawType1BonePasses` 未捕获 `DispatchBegin` 前对空占位资源 `Resource\KatJiggerPhysic\{Config,Centroids,HullLeg} = ref Resource...` 的绑定；
  2. `HlslDx12Shim.BuildShapeKeyPipelines` 正则 `^cs-t(5[1-9])` 漏收 `cs-t60+`，且按 `LastOrDefault(p => p.Comp == expectedComp)` 忽略寄存器号导致 `x72/y72/z71/w71` 覆盖 `x70..w70`；
  3. `DrawLoweringPass.BodyUsesKatMatcapFxTransitively` 将仅调用防御性 `CommandList\KatMatcapFX\Clear` 的 `FaceA` 误判为启用 KMC 叠加绘制，且 `PortIniValidator.HasTransitiveDraw` 漏将 `CommandList\PB\KMCDraw` 计入有效传递绘制。
- **通用修复方案**：
  1. **共享物理库自动合成与 PreSkin 引用提升**（[`ModSourceVfs.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/ModSourceVfs.cs)、[`ModExecutionGraph.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/ModExecutionGraph.cs)、[`PreSkinChainBuilder.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinChainBuilder.cs)）：内置标准 `KatJiggerPhysic.ini/.hlsl` 嵌入式资源，当源包引用 `KatJiggerPhysic` 且未自带 `namespace = KatJiggerPhysic` 时自动注入 VFS；`TryStaticFoldVsT0Condition` 支持 `$var` 操作数折叠，`ScanDrawType1BonePasses` 自动捕获并提升跨命名空间资源占位 `ref` 绑定与目标 `.buf` 资产。
  2. **多寄存器 10+ 通道 `ShapeKey` 映射**（[`HlslDx12Shim.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Converter/HlslDx12Shim.cs)）：扩展槽位匹配至 `cs-t51..t99`，按出现序提取 `distinctRegs` 并以 `(regGroup = (slot - 51) / 4, comp = (slot - 51) % 4)` 精确配对多寄存器权重表达式。
  3. **`KMCClear` / `KMCDraw` 降级与校验**（[`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs)、[`PortIniValidator.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/PortIniValidator.cs)）：`BodyUsesKatMatcapFxTransitively` 不再将纯 `Clear` 视为 KMC 绘制（`LowerRunStmt` 独立转译 `KMCClear`），`PortIniValidator` 将 `CommandList\PB\KMCDraw` 与 `$\PB\kmc_auto/_count` 纳入传递绘制识别。
  4. **回归单测**：在 [`V4BonePhysicsRewriteTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4BonePhysicsRewriteTests.cs) 新增 3 项单测（全量 **525 / 525 通过**）。
- **适用边界**：通用覆盖所有调用外部 `KatJiggerPhysic` 共享物理库、使用 `>=10` 通道多寄存器 `ShapeKey` 以及含防御性 `KatMatcapFX\Clear` / `KMCDraw` 的 DX11 角色 Mod。

### KB-099：大世界 `KatMatcapFX` 油光三角面分格、`Multiply`/`Screen` 丝袜混合与 `alias_scope` 残留、以及简「漪光夜曲」鞋跟刀翼 `ShoeAC` 补齐

- **实机症状**（代表样本：`44b326` 简·漪光夜曲 `janedoe_sensual_rabbit.rar` & 菲欧妮 `Phoenix Midnight 1.1` `phoenix_b667f.zip`）：
  1. 简在大世界场景下，腿部/丝袜与身体的油光（MatCap）高光变成「一格一格」的多边形三角面网格（角色展示界面相对不明显）；
  2. 简「漪光夜曲」在选角/展示界面高跟鞋后跟上的红黑刀翼配件未被隐藏；
  3. 菲欧妮开启丝袜（`$pantyhose = 1`）时薄黑丝不生效/发白泛亮（注：若测试者在 `< v3.2.0` 的旧版管理器与旧 `d3d12.dll` 上单独导入新 Mod ZIP，还会因缺少 `pb_core.ini` KMC 管线与 `StructuredBuffer` 清零修复而同时复现 2D 菜单大字乱码与 KMC 完全无响应）。
- **取证与排查过程**：
  1. **反汇编 ZZZ 3.4 全部 15 个 `@toonFragment` 像素着色器**：
     - **VS→PS TBN 插值顺序（核心根因）**：所有 15 个 `@toonFragment` 均按 **`TEXCOORD2.xyz = World Normal (N)`、`TEXCOORD3.xyz = World Tangent (T)`、`TEXCOORD4.xyz = World Bitangent (B)`** 传入（`N_world = normalize(nx*TEXCOORD3 + ny*TEXCOORD4 + nz*TEXCOORD2)`）。旧版 `pb_kmc_apply.hlsl` 错写成 `T = TEXCOORD2, B = TEXCOORD3, N = TEXCOORD4`，等价于把随 UV 岛/镜像频繁翻转的**副切线 `B`**当成法线 `N`（简 `Pantyhose` 小腿段 `Z=0.20..0.60` 仅 `30` 处 `B` 跳变，而脚踝 `Z<0.20` 骤增至 `420` 处、`Shoe` 高跟鞋达 `357` 处），直接导致角色界面脚踝出现硬分界、大世界高跟鞋与脚踝碎成钻石三角面、大腿/兔女郎服斑驳发花；
     - **`unity_MatrixV` 双布局**：角色展示/选角 PS（`36b2c3c37e57ca47`、`bfff786484e2c872`）的列主序 `unity_MatrixV` 位于 **`cb0[119..121]`**（`_WorldSpaceCameraPos` @ `cb0[55]`，`cb0[127..130]` 系其他矩阵而非 `MatrixV`）；大世界 PS（`03d28b7ecbf725d9`、`00813d7ef6eb358a`、`1fac259c32de9969`、`32b7f5e35fa1f857`、`d5eaa4e63f38129d`）位于 **`cb0[117..119]`**（`_WorldSpaceCameraPos` @ `cb0[53]`）；旧版硬编码 `cb0[123..124]` 在大世界恒失配落入 `ddx(wp)/ddy(wp)` 平坦三角切向量回退，进一步放大逐三角面网格；
     - **运行时签名适配器约束**：`DX12CustomShaderCompile::CompilePsAdaptedToUpstreamStage` 要求所有 PS 输入语义均可匹配到上游 VS 输出；若在 `pb_kmc_apply.hlsl` 中声明 `SV_IsFrontFace`（光栅化系统值，非 VS 输出），适配器会直接提前返回导致未重排的 PS 与 ZZZ VS 链接失败、整身 KMC 消失变黑。
  2. **拆解菲欧妮丝袜贴图与 `KatMatcapFX.ini` 四种混合方程**：
     - 菲欧妮 `Pantyhose_d6ab34.dds` 实际为深酒红近黑薄纱底图（均值 RGB `(12, 6, 6)`），靠 `$\PB\kmc_blend1 = 3`（Multiply 正片叠底 `Stocking_MC1.dds`，中心 `(244,242,239)`、边缘 `(147,141,140)`）压暗轮廓并叠加 `kmc_blend2 = 1`（Add 高光 `Stocking_MC2.dds`）；
     - 旧 `pb_core.ini` 仅有单一 `blend[0] = add one inv_src_alpha` 且 `P0.x >= 0.5` 一律按 Additive 输出 `float4(mcCol * alpha, 0)`，把 `Multiply (3)` 错算成 `Dst + Stocking_MC1` 导致黑丝整片发白泛亮；
     - 同时核对 DX11 `KatMatcapFX.ini`（L168–183）确认 `$matcap{1..3}_blend` 原生默认值为 `1`（Add，而非 `0` Normal），`strength == 0` 时回退 `1.0`；且 `[ResourceKMCMc1..3]` / `KMCMask1..3` 原先声明了 `alias_scope = draw`，一旦首次 `KMCApply` 阻塞 `IndependentDrawCache`，后续子分段引用写入全局别名表而 `KMCClear` 的 `= null` 只擦局部表，导致 MatCap 跨分段残留。
  3. **校验简 `JaneDoeSkinACShoeAC*.buf` 原始字节 CRC32C**：
     - 计算 `JaneDoeSkinACShoeACIB.buf`（1440 索引转 `R16_UINT`）与 `ShoeACBlend.buf`（548 顶点 × 4B 1-bone，左右脚对称局部坐标 `X=±0.117m`）的 D3D11 缓冲哈希，100% 精确命中 `f7a304e8` 与 `f038d9a5`——证实简「漪光夜曲」除战斗双刀 `Part3`（`9a1ec92b`，4050 索引）与腿环 `Part4`（`449707ff`，204 索引）外，高跟鞋后跟还有一对独立的 1-bone 装饰刀翼配件 `ShoeAC`（DX12 IB `13e68e0a`、1-bone CS `943a90d03368f560`、`t0 = e34624e7`、`t1 = 82ab3b9e`、`vb1 = b95a5655`），此前漏收于 `jane-doe.json`。
- **通用修复方案**：
  1. **修正 `TEXCOORD2=N / 3=T / 4=B` + 双布局列主序 `unity_MatrixV` + 平滑视角基底兜底**（[`Dx12ModService.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Dx12ModService.cs) `pb_kmc_apply.hlsl`）：将 `cb0` 设为 `122`，严格按 `N = TEXCOORD2.xyz, T = TEXCOORD3.xyz, B = TEXCOORD4.xyz` 与 `256/255` 法线解码重建 `N_world`（保持仅使用 VS 输出的 5 个输入语义以兼容 `CompilePsAdaptedToUpstreamStage`）；按 `3×3` 单位正交列校验依次匹配大世界 `cb0[117..119]` 与角色展示 `cb0[119..121]`；兜底分支彻底废除 `ddx/ddy(wp)`，改用 `_WorldSpaceCameraPos`（`cb0[53]` / `cb0[55]`）构造连续平滑的 `V = normalize(camPos - wp)` 正交相机基底。
  2. **补齐 `KatMatcapFX` 全部 4 种混合 PSO、默认值 `blend = 1` 与全局别名清理**（[`Dx12ModService.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/Dx12ModService.cs) `pb_core.ini`）：新增 `[CustomShaderKMCApplyScreen]`（`blend[0] = add inv_dest_color one`）与 `[CustomShaderKMCApplyMul]`（`blend[0] = add zero src_color`，PS 输出 `(lerp(1, mcCol, alpha), 1)`）；将 `$kmc_blend1..3` 初始与 `KMCClear` 默认值对齐为 `1.0`；移除 `[ResourceKMCMc1..3]` 与 `[ResourceKMCMask1..3]` 的 `alias_scope = draw`。
  3. **补齐简「漪光夜曲」`Part5`（`ShoeAC`）指纹**（[`jane-doe.json`](file:///d:/ProjectBunny-Test/ModManager/profiles/jane-doe.json)）：新增 1-bone `Part5`（`dx12IbHash = 13e68e0a`、`dx12Vb1Hash = b95a5655`、DX11 `f7a304e8` / `f038d9a5` / `aa4168d9` / `29a81e40`）。
  4. **回归单测**：在 [`V4Phase3DrawLoweringAndControlFlowTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase3DrawLoweringAndControlFlowTests.cs) 新增 2 项单测验证 4 种混合模式、双 `MatrixV` 布局无 `ddx/ddy` 与简 `ShoeAC` 转换跳过。
- **适用边界**：全角色 `KatMatcapFX` Mod 通用生效（注：`pb_core.ini` 与 `pb_kmc_apply.hlsl` 随新版 Mod 管理器启动/重载自动写入 `DX12ModManager\core\`，测试者需同步升级至新版 Mod 管理器与 `v3.2.0+` `d3d12.dll`，不能在 `v3.1.x` 旧管理器上仅导入 Mod ZIP）。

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
4. **以下 3 类源包属于已知免 AI 自动转换边界外（排查记录归档，2026-12-29）**：
   - **重度自定义实时布料 / 非标准 Blend 布局管线**（如 `ad2c2e` `dracaene_sundress_100.7z`）：含 25 个 `.hlsl`/`.bin`（`CLSolve.hlsl`、`SSDracBareFoot.hlsl`、`S01ArmPose.hlsl`、`S01HairTuck.hlsl` 等），`S01C4Blend.buf`/`S01C5Blend.buf` `max_bone` 高达 `48653`/`53155`，且使用 `if FIRST_INDEX == ... && INDEX_COUNT == ...` 条件分发。
   - **非 Albedo 类纯 DX11 SM5.0 DXBC `ShaderRegex` 自定义光照/GBuffer 着色器**（注：改写漫反射 Albedo 与视角菲涅尔的丝袜/材质类 DXBC `ShaderRegex`——包括 `fc6cd2` `SunbringerMod(Eldreda)_Unfinished_(1).zip` 中的 137 KB `StockingsShader.ini`——已于 **KB-095** 通用攻克并实机验收通过；仅直接篡改非标准 MRT/光照管线的任意 DXBC `ShaderRegex` 仍属自动转换边界外）。
   - **绝区零 1.x 旧合并 IB + 跨 IB 注释宿主绘制**（如 `efb0f2` `daisymeow_belle_bunny_pajama_simple_toggle.zip`）：清理 `belle.json` 的 `bea4a483` 误碰撞（见 **KB-078**）后仍无法自动拆分 37 骨 `hair` + 25 骨 `legs` 及跨 IB 搬迁的 `Body` draw。
   - **仅上传转换后 DX12 产物无 DX11 原包**（如 `cdc8a5`、`387276`、`79418d`、`6e2696`）：缺乏原包对照与复现基线，门户已支持 `wontfix`（不处理）状态与 R2 附件一键清理（2026-12-29 上线）。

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
