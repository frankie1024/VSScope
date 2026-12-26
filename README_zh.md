<div align="center">

<img src="https://raw.githubusercontent.com/frankie1024/VSScope/main/docs/assets/social-preview.jpg" alt="VSScope — 现代化 VapourSynth IDE 与 Vulkan HDR 画质对比工作台" width="100%" />

# VSScope

**现代化 VapourSynth 脚本编辑器 · 零拷贝 Vulkan HDR 预览器 · A/B 压制画质对比工作台**

*Rust 独立进程 `VSCore` 引擎 · 原生 Avalonia UI · 支持 Windows x64 与 Linux x64 (X11 / Wayland)*

[![GitHub Release](https://img.shields.io/github/v/release/frankie1024/VSScope?style=flat-square&logo=github&label=Release&color=00B4D8)](https://github.com/frankie1024/VSScope/releases/latest)
[![PyPI](https://img.shields.io/pypi/v/vsscope?style=flat-square&logo=pypi&logoColor=white&label=PyPI&color=8B5CF6)](https://pypi.org/project/vsscope/)
[![PyPI Downloads](https://img.shields.io/pypi/dm/vsscope?style=flat-square&logo=pypi&logoColor=white&label=Downloads&color=6366F1)](https://pypi.org/project/vsscope/)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64%20%7C%20Linux%20x64-1E293B?style=flat-square&logo=linux&logoColor=white)](https://github.com/frankie1024/VSScope/releases/latest)
[![Vulkan](https://img.shields.io/badge/Vulkan-1.3%2B%20%7C%20Rust%20%2B%20Avalonia-AC162C?style=flat-square&logo=vulkan&logoColor=white)](#%E6%9E%B6%E6%9E%84%E8%AE%BE%E8%AE%A1)
[![License](https://img.shields.io/github/license/frankie1024/VSScope?style=flat-square&color=10B981)](https://github.com/frankie1024/VSScope/blob/main/LICENSE)

[English](https://github.com/frankie1024/VSScope/blob/main/README.md) · **简体中文**

[为什么选择 VSScope](#-为什么选择-vsscope) · [快速安装](#-快速安装) · [核心特性](#-核心特性) · [快捷键](#%EF%B8%8F-常用快捷键) · [命令行与 API](#-命令行与-python-api) · [从源码构建](#%EF%B8%8F-从源码构建)

</div>

---

**VSScope** 是一款专为 **VapourSynth 滤镜开发、BDRip / 动漫压制、HDR 调校与逐帧画质验收** 打造的独立桌面工作台。它将现代化多标签 `.vpy` 编辑器、严格直出 **Vulkan 1.3+** 硬件预览管线，以及完整的 **A/B 画质对比与诊断工具集**（`PSNR` / `SSIM` / `CAMBI` 色带扫描、自动对齐、黑边与脏边诊断、分段 Scening、`slow.pics` 一键上传）融为一体，开箱即用。

---

## ✨ 为什么选择 VSScope？

传统 VapourSynth 压制流程往往需要在老旧编辑器（`vsedit`）、独立 Python/Qt 预览器（`vspreview` / `vsview`）以及各种手动截图/对齐/上传脚本之间反复切换。**VSScope** 用一套原生高性能工作台解决全部痛点：

| 常见痛点 | VSScope 的解决方案 |
| --- | --- |
| **滤镜崩溃连带编辑器闪退、脚本丢失** | **双进程完全隔离架构**：原生 UI（.NET 10 Avalonia）与独立 Rust `VSCore` Worker（`VSScript4` / `VSAPI 4.3` / `VSVulkan4`）分离运行。滤镜崩溃或重计算绝不卡死界面，关闭标签页即干净中止求值。 |
| **色彩映射不准、HDR 预览发灰** | **Vulkan 1.3+ 严格直出管线**：逐帧解析 `_Matrix` / `_Range` / `_Transfer` / `_Primaries` / `_ChromaLocation` / `_SAR`，内置 HDR10 PQ/HLG 色调映射（`BT.2390` / `Mobius` / `Reinhard` / `Clip` / `Nit Map`）与 Dolby Vision RPU/P5 检测。 |
| **A/B 对比繁琐、不同步、对齐费时** | **GPU 卷帘 / 并排 / 差异（绝对值、有符号、热力图）/ 闪烁对比**，支持显存帧定格（Snapshot Pin）、按住 `Tab` 瞬切、按住 `Z` 双画面像素放大镜，以及时空 **Auto-Align 自动对齐**（`ΔB` 帧偏移 + 亚像素位移，一键写入脚本）。 |
| **找烂帧、查色带、切段、传 `slow.pics` 麻烦** | 内置 **`PSNR` / `SSIM` / `CAMBI`** 烂帧与色带扫描、36 帧**黑边/可变边/脏边/交错/锯齿自动诊断**、多格式 **Scening 分段**（`qpfile` / Aegisub / `replace_ranges` / x264 / x265 / Av1an Zones），以及一键导出 **离线 HTML 对比页 / PNG 对比包 / `slow.pics`**。 |
| **Qt / .NET / Python 依赖地狱** | **自包含 PyPI Wheel**（`pip install vsscope`）与**免安装桌面绿色包**均内置运行时，零冗余重依赖，自动继承当前 `venv` / `uv` 虚拟环境。 |

---

## 🚀 快速安装

请从以下两种方式中**任选其一** *（Windows 用户建议只选一种，避免 `PATH` 冲突）*：

### 方式一：PyPI 自包含 Wheel *（推荐用于 Linux 及 `venv` / `uv` 压制环境）*

```bash
pip install vsscope
# 或使用 uv：
uv tool install vsscope
```

安装后直接在终端输入 `vsscope` 即可启动。Wheel 已打包全部原生二进制文件，**无需单独安装 .NET 或 Qt**，并自动继承当前激活的 Python 虚拟环境。

### 方式二：绿色免安装桌面包 *（推荐 Windows 双击 `.vpy` 及 FlowEncode 联动用户）*

1. 前往 [**GitHub Releases**](https://github.com/frankie1024/VSScope/releases/latest) 下载最新压缩包：
   - **Windows x64**：`VSScope-*-win-x64.zip`
   - **Linux x64**：`VSScope-*-linux-x64.tar.gz`
2. 解压后直接运行 `VSScope.exe`（Windows）或 `./VSScope`（Linux）。
3. *（可选，Windows）* 在 **设置** 中一键开启 `.vpy` 文件关联，即可在资源管理器中双击脚本直接打开（无需管理员权限）。

### VapourSynth 运行时与现代滤镜生态 (`vsjetpack`)

- **必需运行时**：[VapourSynth](https://www.vapoursynth.com/) R65+（推荐使用 `pip install vapoursynth` 安装 **R74–R82+** 以支持 `VSVulkan4`）。
- **推荐现代滤镜与源滤镜栈**：现代 VapourSynth 生态已通过 PyPI 上的 **`vsjetpack`** 分发（替代旧版 `vsrepo`）：

```bash
pip install "vsscope[jet]"          # 安装 VSScope + 核心 vsjetpack
pip install "vsjetpack[source]"     # 安装源滤镜（lsmas, ffms2, bestsource 等）
pip install "vsjetpack[full]"       # 安装完整 JET 滤镜套件（降噪/去色带/抗锯齿/遮罩/缩放/反交错）
```

未包含在 `vsjetpack` 中的独立 C/C++ 原生插件，依然可直接放入 VapourSynth 的 `plugins` 目录加载。

---

## 🔥 核心特性

### ⚡ 进程隔离引擎与 Vulkan 1.3+ 直出预览
- **跨厂商 GPU 加速**：兼容 NVIDIA / AMD / Intel 显卡，零拷贝外部表面直出呈现，异常环境下自动无缝回退共享内存管线。
- **像素级检视工具**：可选缩放核（`Auto` / `Nearest Neighbor` / `Bilinear`）、自定义缩放百分比、按住 `Z` 呼出高精度**像素放大镜**（对比模式下支持 `M` 切换双画面 `A|B` 放大镜）、`8×8`–`64×64` 宏块/CTU 网格叠加，以及无损临时 `FrameInfo` HUD 浮层。
- **原生位深平面与直方图**：动态分离检视 YUV / RGB 单平面、**2×2 GPU 四分平面视图**，以及实时**原生位深直方图 HUD**（亮度 / 全平面、线性 / 对数刻度、TV Range 溢出统计）。

### 🎨 精准色彩管理、HDR 与 Alpha 通道
- **完整色度元数据支持**：覆盖 SD BT.601、1080p SDR BT.709 与 UHD 4K HDR10 PQ/HLG，按帧读取 H.273 / VSAPI 4 帧属性。
- **交互式 HDR 色调映射**：实时切换 `BT.2390` / `Mobius` / `Reinhard` / `Clip` / **`Nit Map`（亮度热图）**，自动识别 **Dolby Vision RPU / Profile 5**。
- **暗部与瑕疵辅助检视**：可调增益的 `ShadowBoost`（暗部提亮）与 `EdgeHighlight`（边缘增强），以及 **4 模式 GPU Alpha 通道**检视。

### 🔍 专业 A/B 对比、画质指标与智能诊断
- **实时 GPU 对比模式**：**卷帘（Wipe）**、**并排（Side-by-Side）**、**差异（绝对值 / 有符号 / 热力图）**、**闪烁（Blink）**，支持显存快照定格（Pin）、按住 `Tab` 瞬切以及多输出同步模式（按帧 / 按时间 / 独立）。
- **时空自动对齐（Auto-Align）**：自动计算两路视频的帧偏移（`ΔB`）与亚像素空间位移，支持一键应用到脚本或复制代码片段。
- **烂帧与色带扫描**：内置 **`PSNR` / `SSIM`**（支持 A vs B 或直接选取外部成品视频）及 Netflix **`CAMBI`** 色带扫描（可配置 `30f`–`240f` 采样数），快速定位画质最差帧。
- **交互裁边与 36 帧自动诊断**：支持四边拖拽裁切（自动生成 `std.Crop` / `std.CropAbs` 并智能合并上游裁边），内置 36 帧全自动诊断：检测黑边、可变黑边、Y/U/V 脏边、交错/拉丝（给出 `vivtc`/`bwdif` 建议）与斜线锯齿（给出 AA 抗锯齿建议）。

### 🎬 章节、帧属性、分段 Scening 与对比图导出
- **语义化 FrameProps 面板**：按类别结构化解析 H.273 / VSAPI 4 帧属性，自动高亮拉丝（Combing）与场景切点标记。
- **章节与原盘拼接点**：支持 OGM 章节导入/导出、自动提取 MKV/MP4 内嵌章节（`ffprobe`），以及蓝光原盘 `.mpls` PlayItem 拼接点检测。
- **带标签分段 Scening**：快捷键 `I` / `O` 快速打点，支持多格式导入导出：**`qpfile`**、**Aegisub Keyframes**、**`replace_ranges`**、**x264/x265 Zones** 与 **Av1an Zones**。
- **对比篮与 `slow.pics` 导出**：跨重启持久保存书签帧（连拖拽的视频和未保存草稿也保留），支持智能抽帧、自定义命名模板、静默截图（`S` / `Ctrl+S`），以及一键导出**离线交互 HTML 对比包**、**PNG 对比图集**或直传 **`slow.pics`**。

### ✍️ 高效压制脚本 IDE（兼容 `vsview` / `vspreview`）
- **无缝兼容现有脚本**：内置 `vsview` / `vspreview` 兼容层（按数字键 `0`–`9` 瞬切多路输出），老脚本无需改写即可直接预览。
- **滤镜链节点条**：按下 `Shift+F5` 即可粘性预览滤镜链中任意中间节点，一键对比滤镜处理前后效果。
- **丝滑编辑体验**：Chrome 风格多标签栏、左右分屏对比编辑（自动换行）、拖入媒体或裸流（`.mkv`, `.mp4`, `.m2ts`, `.avc`, `.hevc`, `.264`, `.265`, `.dgi`, `.d2v`, `.mpls` 及图片）自动生成极简可压制 `.vpy` 草稿（`lsmas` → `bs` → `ffms2`）。
- **智能补全与生态联动**：实时 `VSAPI` + Python 语法诊断、可选参数签名提示条、第三方 Python 包补全 / 悬停文档 / `F12` 跳转定义（支持 Jedi 或标准库反射）、分类 JET 3.0 代码片段与用户模板库、中英双语界面，以及 Windows 端 `F9` 压制前检查 + **FlowEncode** 一键联调。

---

## ⌨️ 常用快捷键

<details>
<summary><b>点击展开预览窗口与编辑器核心快捷键</b></summary>

### 预览窗口
| 快捷键 | 功能 |
| --- | --- |
| `F5` / `Ctrl+R` | 重新求值并刷新预览 |
| `F6` | 快速切回脚本编辑器 |
| `0`–`9` | 切换输出节点（对比模式下设槽位 A，`Shift+0`–`9` 设槽位 B） |
| `Space` | 播放 / 暂停 |
| `←` / `→` | 逐帧后退 / 前进 |
| `Shift+←` / `Shift+→` | 跳转上一 / 下一关键帧 |
| `Alt+←` / `Alt+→` | 跳转上一 / 下一场景切点 |
| `[` / `]` | 跳转上一 / 下一章节 *（放大镜开启时调节放大倍率）* |
| `C` / `Shift+C` | 循环切换对比模式（卷帘 / 并排 / 差异 / 闪烁） |
| `Tab` *(按住)* / `X` | 按住瞬切 A/B 画面 / 互换槽位 A ↔ B |
| `Alt+,` / `Alt+.` | 微调槽位 B 帧偏移（`-1` / `+1`） |
| `Z` *(按住)* / `Shift+Z` | 临时 / 锁定像素放大镜（按 `M` 切换双画面 `A\|B` 放大镜） |
| `F` / `Alt+F` | 切换色彩平面滤镜 / 重置所见即所得视图 |
| `B` | 收藏当前帧至对比篮 |
| `I` / `O` | 标记分段起点（In） / 终点（Out） |
| `S` / `Ctrl+S` / `Ctrl+C` | 静默截 PNG / 另存 PNG / 复制当前帧到剪贴板 |
| `Ctrl+0` / `Ctrl+1` / `+` / `-` | 适配窗口 / 100% 原比例 / 放大 / 缩小 |
| `H` / `F11` / `F1` | 切换底栏紧凑度 / 全屏 / 查看完整快捷键速查表 |

### 脚本编辑器
| 快捷键 | 功能 |
| --- | --- |
| `F5` / `Shift+F5` | 求值并预览 / 粘性预览当前滤镜链节点 |
| `F12` / `Ctrl+Space` | 跳转到定义 / 手动触发代码补全 |
| `Ctrl+\` | 开关左右分屏编辑器 |
| `F9` *(Windows)* | 压制前预检并交接至 FlowEncode |

</details>

---

## 💻 命令行与 Python API

### 命令行快捷用法

```bash
vsscope                          # 启动 VSScope
vsscope script.vpy [-f 1200]     # 打开脚本 / 视频 / 图片（可选直接定位到第 1200 帧）
vsscope a.mkv b.mkv [-f 1200]    # 直接以 GPU 卷帘模式对比 2 个及以上视频或图片
vsscope goto 420                 # 通知已运行的预览窗口跳转到第 420 帧
vsscope focus                    # 唤起已运行的 VSScope 窗口到前台
```

### Python 辅助接口

```python
import vsscope

if vsscope.is_preview():
    vsscope.set_output(src, name="源片", index=0)
    vsscope.set_output(filtered, name="滤镜后", index=1)
else:
    filtered.set_output(0)
```

*（直接调用 `vsview.set_output(...)` 或 `vspreview.set_output(...)` 的脚本同样开箱兼容。）*

---

## 🏗️ 架构设计

```text
┌─────────────────────────────────────┐          IPC + 零拷贝显存表面 / SHM         ┌──────────────────────────────────────────┐
│   VSScope.App (.NET 10 / Avalonia)  │ ◄─────────────────────────────────────────► │   vsscope-worker (Rust / Edition 2024)   │
│  • Fluent 2 多标签代码编辑器         │                                             │  • 进程隔离常驻 VSCore (VSAPI 4.3)       │
│  • 智能补全与滤镜链节点条            │                                             │  • Vulkan 1.3+ 计算与渲染直出管线        │
│  • Scening、对比篮与多格式导出       │                                             │  • HDR 色调映射、画质指标与智能诊断      │
└─────────────────────────────────────┘                                             └──────────────────────────────────────────┘
```

---

## 🛠️ 从源码构建

**环境依赖**：Rust `1.85+`（Edition 2024）、.NET `10` SDK、VapourSynth `R65+`（推荐 `R82` 以启用 `VSVulkan4`）。

```bash
# 编译 Rust Worker 与 Avalonia 桌面端
cargo build --release --workspace
dotnet build src/VSScope.slnx -c Release
dotnet run --project src/VSScope.App -c Release

# 打包自包含 PyPI Wheel 与免安装绿色桌面包
python scripts/build_wheel.py --out-dir dist --archive-dir dist-desktop
```

### 运行测试与检查

```bash
cargo clippy --workspace --all-targets -- -D warnings
cargo test --release --workspace
dotnet test src/VSScope.slnx -c Release
```

---

## 🤝 参与贡献与反馈

遇到 Bug、有新功能建议，或想交流 VapourSynth 压制工作流？

- 🐛 欢迎提交 [**GitHub Issues**](https://github.com/frankie1024/VSScope/issues) 反馈 Bug 或建议功能
- 💬 欢迎在 [**GitHub Discussions**](https://github.com/frankie1024/VSScope/discussions) 交流 VapourSynth 滤镜配置与压制经验
- ⭐ 如果 **VSScope** 提升了你的压制与调滤镜效率，欢迎点亮右上角的 **Star** 支持！

## 📄 开源协议

本项目基于 **`GPL-3.0-only`** 协议开源，详见 [LICENSE](https://github.com/frankie1024/VSScope/blob/main/LICENSE)。
