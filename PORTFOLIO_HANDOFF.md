# yuSnip UI/UX 作品集与产品推广 — 跨机交接文档（Antigravity Handoff）

> **给新电脑上的 Antigravity（接手必读）**
>
> 这是一份跨设备交接文档，用于无缝继续 **yuSnip 高级 UI/UX 作品集（Behance + 站酷）** 的规划与制作。
> 接手后请按以下顺序执行：
> 1. **先探测新机环境**：检查 GPU 型号、以及 `blender`、`node`、`python`、`ffmpeg` 是否安装，并检查是否已安装官方 **Blender MCP 插件**。
> 2. **向用户确认「五、待拍板的 3 个决策项」**，锁定 Gate 0。
> 3. **确认后直接进入 Gate 1（分镜脚本与版面大纲）**。**严禁**在锁定 `DESIGN_LOCK`（Gate 2）之前提前跑重渲染或批量生成全量素材。

---

## 一、项目与作品集核心定位

- **产品名称**：`yuSnip`（Windows 开源截图 / 贴图 / 标注 / 长截图 / OCR / 流式翻译 / AI 抠图 / 录屏工具）
- **官方链接**：
  - 官网：https://yusnip.top
  - GitHub 仓库：https://github.com/yusnip/yuSnip
  - 当前线上版本：`v1.7.4`（`main` 分支 HEAD：`dc9ef57`，与 `origin/main` 同步）
- **核心卖点（贯穿全案）**：**「由设计师亲自设计的 Windows 截图工具」**
- **投放平台与目的**：
  - 目标平台：**Behance** 与 **站酷（Zcool）**
  - 双重目标：以 **产品推广为主**，同时可作为用户 **个人 UI/UX 作品集**
- **协作方式**：用户自述不擅长专业 UI/UX 作品集排版与 3D 动效，希望由 **Agent 全权主导设计与生产**；但必须严格遵守下方的分阶段审校机制，避免闷头做完不符合预期，浪费时间与 token。

---

## 二、协作机制：4-Gate 分阶段审校流程

| 阶段 | 目标 | 当前状态 | 交付与放行条件 |
| :--- | :--- | :--- | :--- |
| **Gate 0** | 风格标杆与技术路线对齐 | **90% 完成** | 已确定 2 个 Behance 标杆；仅剩下方 **3 个决策项** 待用户拍板。 |
| **Gate 1** | 分镜脚本与版面大纲 | 未开始 | 输出完整分屏结构、每屏镜头类型（3D 渲染 / UI 动效 / 静态排版）、文案框架与交付物清单。**用户确认前不启动重渲染。** |
| **Gate 2** | 3 张核心视觉样张 + `DESIGN_LOCK` | 未开始 | 仅制作 3 块关键样板（如：主视觉 Hero 3D 镜头 + 1 块核心功能 UI 动效帧 + 1 块排版详情板）。用户确认材质、光影、字体与配色完全达标后，锁定 `DESIGN_LOCK`。 |
| **Gate 3** | 全量自动生产与视觉自检 | 未开始 | 严格按 `DESIGN_LOCK` 批量渲染 3D 镜头、合成 60fps 动效、切片输出 Behance / 站酷规格（2800px 视网膜长图 + MP4 / 高清动图），并通过浏览器预览自检无穿帮、无截断后交付。 |

---

## 三、Gate 0 已锁定的视觉标杆与风格拆解

用户已选定以下两个 Behance 项目作为核心审美标杆：

1. **Windows 11 - Holidays 2024**
   - 链接：https://www.behance.net/gallery/203576623/Windows-11-Holidays-2024
   - 背景：微软合作 3D 工作室 **Not Real** 出品（ADCE 奖）。
   - 视觉特征：明亮柔和的棚拍全局光、3D 磨砂玻璃/亚克力材质折射、立体悬浮界面卡片、浅景深虚化、温暖且克制的生活感叙事。

2. **Introducing Copilot in Windows 11**
   - 链接：https://www.behance.net/gallery/201730703/Introducing-Copilot-in-Windows-11
   - 背景：微软设计团队及相关 3D 工作室作品。
   - 视觉特征：流动光效（Bloom）、高折射玻璃与金属渐变、丝滑侧栏/浮窗 UI 微交互、高对比科技感。

### 目标视觉双层架构
要还原上述水准，单靠平面排版或普通网页特效无法实现，需拆解为两层：
- **3D 物理光追层（CGI）**：亚克力/毛玻璃折射、柔和全局光、微距景深、3D 悬浮 UI 界面层与电影感运镜。
- **2D UI 微交互与排版层（Motion UI）**：yuSnip 真实高清界面拆解（截图框选、贴图、流式图片翻译、AI 抠图、标注、设置页等）+ 大字排版节奏与 Behance / 站酷切片。

---

## 四、推荐渲染与生产工具栈（Agent 驱动）

### 路线 A（强烈推荐 · 最接近 Windows 11 原片质感）
- **3D 渲染：`Blender`（免费开源）+ 内置 `Cycles` 物理光追引擎**
  - 如新机配备 NVIDIA RTX 显卡，启用 **OptiX** 硬件光追加速。
  - Agent 通过编写 Python (`bpy`) 脚本以及官方 **Blender MCP 插件**（Marketplace ID：`antigravity-plugins-official/plugin/blender`）自动搭建 3D 场景、调玻璃/磨砂材质与三点棚拍布光、控制相机运镜并无头渲染 4K 静帧及关键镜头。
- **2D UI 动效合成：`Node.js` + `Remotion` + `FFmpeg`**
  - 将 Blender 渲染的 3D 镜头与 yuSnip 真实高清界面叠加合成，导出 Behance / 站酷所需的 **60fps MP4、高清动图（GIF/WebP）和 2800px 视网膜长图**。
- **辅助工具与技能**：
  - 内置 `image-generator`（Nano Banana）：生成柔和光效背景/贴图辅助。
  - `ui-ux-pro-max` 技能：辅助排版规范、配色层次与设计系统一致性。
  - 如新机安装 Adobe Photoshop，可配合 `photoshop` MCP 做精修。

### 路线 B（免装 3D 软件 · 最快出片）
- **`Three.js` / `WebGL` + `Remotion` + AI 棚拍视觉图**
  - 无需安装 Blender，纯用 Node.js 生态跑 WebGL 3D 镜头 + AI 生成光效底图 + Remotion UI 动效。
  - 迭代速度比路线 A 快 3–5 倍，但玻璃折射与全局光阴影的真实感略逊于 Blender Cycles 离线光追。

*(注：原旧机配置为 `NVIDIA GeForce RTX 3060 Ti`，已装 `Node.js` / `Python`，未装 `Blender` / `FFmpeg`。新机接手时请重新检测。)*

---

## 五、接手后第一时间向用户确认的 3 个决策项（Gate 0 → Gate 1）

请在探测完新机环境后，先简洁列出以下 3 个问题让用户拍板：

1. **技术路线**：走 **路线 A（装免费 Blender，冲真 3D 光追）**，还是 **路线 B（免装软件，WebGL + AI + Remotion 快速出片）**？
2. **光影色调**：更偏 **明亮柔和毛玻璃（Windows 11 Holidays 风）**、**深色炫光科技感（Copilot 风）**，还是 **明暗双主题穿插（呼应 yuSnip 浅色/深色模式）**？
3. **文案语言**：**中英双语**（大标题英文 + 核心说明中文，Behance 和站酷一套通吃），还是 **纯中文**？

---

## 六、附：yuSnip 主项目当前状态与待办备忘

为避免换机后丢失主仓库关键背景，保留以下精简摘要：

- **仓库与发布状态**：
  - 分支 `main`，最新提交 `dc9ef57`（已推送，与 `origin/main` 同步）。
  - 最新线上版本：`v1.7.4`（已发布至 GitHub Release 与 `https://yusnip.top`）。
  - `v1.7.4` 主要变更：贴图文字识别三档策略与防卡顿（Issue #144）、移除冗余「启用翻译」开关并重构 OCR 与翻译设置四卡片布局（Issue #145）、贴图卡顿低开销诊断日志、自定义动作覆盖对齐（`provider=ai`、`Direct` 模式）。
  - 签名基础设施：`docs/README.md` / `docs/README.en.md` 已补齐 `Code signing policy` 与隐私政策；`YuSnipSetupUI` 已支持解析签名后的 PE `IMAGE_DIRECTORY_ENTRY_SECURITY`；`tools/BuildDistribution.ps1` 支持 `-StageOnly` / `-FromStagedDir`；`.github/workflows/release-signpath.yml` 两阶段签名工作流已完成云端 dry-run（`sign=false` 通过）。

- **外部待办（SignPath Foundation 免费开源代码签名）**：
  - 已提交 SignPath Foundation 申请（`https://signpath.org/apply.html`）。
  - 已按审核员 **Phillip Deng（`oss-support@signpath.org`）** 要求邮件补充了 7 条第三方中文评测/社区链接与 GitHub 活跃数据，目前**等待复审回复**。
  - 审核通过后再执行：
    1. 将 `installer/yuSnip.iss` 默认安装目录迁至 `C:\Program Files\yuSnip`；
    2. **仅**为安装版启用 `uiAccess="true"`（解决录屏光标被 Quicker 轮盘遮挡问题；便携版 `Portable.zip` 保持不开启）；
    3. 升级 `.github/workflows/release-signpath.yml` 中相关的 Node 20 Actions 版本。

- **仓库操作红线**：
  - 未经用户明确要求，不修改 `docs/build-and-release.md` 或 `website/`。
  - 严禁读取或打印 `settings.ini`、`.local-private/` 中的任何密钥、IP、SSH 主机或凭证信息。
