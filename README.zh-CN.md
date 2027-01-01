# Fairy.StereoDirection

![Illustration of a ring highlighting a source 55° right of center.](docs/direction.svg)

[体验左右声像演示](https://yizhiqianxingzhe.me/?lang=zh#demo) · [查看基准测试](benchmark/README.md)

网页演示由你手动指定声源位置。Windows 组件会从系统音频中估计方向。

**面向无障碍与静音场景的 Windows 非侵入式只读 360° 空间声场可视化引擎。**

[English](README.md) | [简体中文](README.zh-CN.md)

Fairy.StereoDirection 将系统立体声与双耳空间音频实时转化为低认知负荷、余光可读的 360° 镂空方向圆环，并运行在 Windows 原生 `Win+G` 浮层托管框架（Xbox Game Bar UWP 扩展接口）中。项目旨在服务**单耳听力损失（SSD）人群、听障人士**、空间音频研究者，以及在宿舍、办公室等**只能静音或外放环境**下使用电脑的普通用户。

> **只读架构与开源纯净声明**
> - **零内存读取、零 DLL 注入、零 API Hook**：音频仅通过 Windows 标准 `WASAPI` 回环采集；默认 `audio_only_generic` 档位**完全不抓屏（`0` 次 GDI 调用）**；可选视觉朝向插件仅在手动启用时使用只读 `GDI BitBlt`。
> - **100% MIT 开源模板**：本公开仓库默认仅分发纯数学解析构建的 MIT 模板（`Engine/hrtf/binaural_profile_analytical.json`），不含任何私有录音或第三方受限音频资产。

---

## 核心特性

- **实时多声源并发分解（`Desktop/Dsp/`）**：零分配 512 点 STFT-DUET 分离器，30 Hz 并行追踪最多 **4 路独立方向声源**，支持 44.1–192 kHz 采样率、居中突发强声抑制，以及 5.1/7.1 离散环绕声 Gerzon 方位直出。
- **8 KB 无锁 Seqlock 共享内存总线（`Shared/StereoIpcProtocol.cs`、`Engine/ipc_shm.py`）**：零磁盘轮询低延迟 IPC，串联 C# 音频回环采集端、Python 空间融合引擎与 UWP 方向圆环叠层。
- **静止态与运动态联合 360° 前后解歧义（`Engine/`）**：
  - **28 频带双耳耳廓 CASA Glimpse 似然器**（`Engine/binaural.py`）支持监听者完全静止时分辨前后方位，并配备零相位差（Zero-IPD）零假设门控，避免普通纯幅度摆位立体声误触发 360° 定位。
  - **72 格世界坐标贝叶斯圆周追踪器**（`Engine/fusion/circular_tracker.py`）统一融合双耳频谱、球面运动学（`Engine/fusion/kinematics.py`）与周期脉冲谐波追踪（`Engine/pulse_bearing.py`）。
- **可插拔 `YawProvider` 与场景配置档（`Engine/providers/`、`Engine/profiles/`）**：
  - `audio_only_generic`（**默认**）：**零抓屏（`0` 次 GDI 调用）**，纯音频双耳 360° 通用模式，可在任意桌面应用、音视频播放、会议或空间媒体流中直接运行。
  - `visual_compass_overlay`：可选只读视觉朝向插件，基于抗叠层对数极坐标 FFT + 2D 相位相关（`Engine/vision/minimap_tracker.py`）与可配置归一化先验坐标。
- **无障碍镂空圆环界面（`RadarOverlayView.cs`、`StereoPage.cs`）**：
  - 纯 360° 方向尖标 + 身后双侧警示副翼（形状与颜色双重冗余编码）、25%–95% 单层透明度调节，以及 **3 套内置无障碍配色方案**：
    1. **经典红（Classic Red）**
    2. **色盲友好 · 蓝橙（Colorblind Blue / Orange）**：基于 Okabe-Ito / Paul Tol 色觉障碍安全配色，红绿色盲/蓝色盲均可清晰区分前后
    3. **高对比度（WCAG High Contrast）**：亮青前方 + 明黄身后 + 深色对比描边，兼顾亮暗背景可读性

---

## 系统架构

```mermaid
flowchart LR
    A["Windows 默认音频输出<br/>(只读 WASAPI 回环)"] --> B["Desktop/StereoCapture.exe<br/>(C# 512 点 STFT-DUET 4 路分离)"]
    B -->|"Slot 1 & 3 (8 KB 无锁 Seqlock SHM)"| C["Engine/fairy_core_engine.py<br/>(配置档加载 + 多轨融合仲裁)"]
    P["Engine/providers/<br/>audio_only (默认) 或 visual_compass"] -->|"YawSample (顺时针偏航, epoch)"| C
    C -->|"28 频带 CASA Glimpse<br/>72 格贝叶斯圆周滤波<br/>球面运动学 / 脉冲追踪"| D["Slot 2 & 4<br/>(逐轨 360° 方位)"]
    D --> E["Windows Win+G UWP 浮层<br/>(无障碍镂空 360° 方向环)"]
    E -->|"Slot 0 租约与开关"| B
```

---

## 快速开始（本地构建与使用）

### 环境要求
- Windows 10/11（x64，开启“开发人员模式”以支持本地开发旁加载）
- Visual Studio 2022/2026（勾选 UWP 桌面工作负载与 Windows SDK `10.0.26100.0`）
- Python 3.10+，安装 `numpy` 与 `Pillow`（`pip install numpy pillow`）

### 1. 一键环境自检、构建与安装
```powershell
# 环境预检（自动探测 MSBuild、Windows SDK、.NET csc、Python 3.10+ 与 numpy/pillow）
powershell -ExecutionPolicy Bypass -File .\scripts\install_dev.ps1 -CheckOnly

# 一键构建、SHA-256 核验、双端自检并注册至 Windows Win+G 浮层（纯音频无障碍默认档）
powershell -ExecutionPolicy Bypass -File .\scripts\install_dev.ps1 -Profile audio_only_generic
```

**升级到 v1.4.3.1**　请先停止采集并关闭小组件，保留已注册的应用目录。安装脚本会在新目录构建，确认旧界面和采集进程均已退出后再切换。加上 `-BuildOnly` 可只构建和自检。详见[会话恢复与回归测试](ReleaseTools/README.md)。

### 2. 为你自己的耳机 / 空间音效做本地双耳校准（10–12 秒，纯本地零上传）
个性化 28 频带校准在 6 名未见真人 CIPIC 测试中将静止态 360° 覆盖率提升 **3.4×**（`13.9% → 47.6%`，半球准确 `97.8%`，中位误差 `1.0°`）：
```powershell
# 方式 A（推荐）：12 秒连续 360° 旋转实录校准（按一次回车，匀速转一圈即可）
python -B .\tools\calibrate_binaural.py --live-orbit --name my_headset

# 方式 B：交互式 3 角度实时 WASAPI 回环采集（+45°、+90°、+135° + 可选左右声道偏置检测）
python -B .\tools\calibrate_binaural.py --live --name my_headset

# 方式 C：从本地立体声 WAV 片段或公开 CIPIC 受试者直接生成
python -B .\tools\calibrate_binaural.py --name my_headset --clip 45:front_r.wav --clip 90:right.wav --clip 135:back_r.wav
python -B .\tools\calibrate_binaural.py --name cipic017 --from-cipic 017
```
生成的 `Engine/hrtf/local_*.json` 与 `Engine/profiles/local_*.json` 已被 `.gitignore` 自动屏蔽，不会混入公开提交。

### 3. 运行零抓屏探针与内置自检
```powershell
.\Desktop\StereoCapture.exe --selftest
python -B .\Engine\fairy_core_engine.py --mode selftest
python -B .\Engine\fairy_core_engine.py --list-profiles
python -B .\Engine\fairy_core_engine.py --mode live --profile audio_only_generic --duration 2.0
```

### 4. 运行可完全复现的开源评测基准（真人 CIPIC 或零下载 MIT 离线模式）
```powershell
# 方式 A：12 名 UC Davis CIPIC 真人 HRTF（6 名训练 / 6 名严格未见留出）
python -B .\benchmark\run_benchmark.py --download-cipic
python -B .\benchmark\plot_results.py

# 方式 B：纯离线零下载模式（内置 MIT 解析球头 + 耳廓凹陷 HRTF）
python -B .\benchmark\run_benchmark.py --synthetic-only
```

### 5. 上传 GitHub 前的隐私与纯净自检
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\check_oss_hygiene.ps1
```

---

## 可复现开源评测基准（`benchmark/`）

以下图表与全部数据均由本仓库**真实生产 C# STFT-DUET 采集管线（`Desktop/Dsp/*.cs`）+ Python 融合/视觉引擎（`Engine/`）**在公开 **UC Davis CIPIC 真人 HRTF 数据库**（6 名训练受试者 `003–012` vs. 6 名严格未见留出真人 `015–021`）上直接运行产出，不含任何第三方受限素材。详见 [`benchmark/README.md`](benchmark/README.md) 与 [`benchmark/results/summary.json`](benchmark/results/summary.json)。

### 1. 单声源宽带声像坍缩 vs. STFT-DUET + CASA Glimpse 360° 多源分解
![单声源 vs 多声源 360 分解对比](benchmark/results/fig1_single_vs_multisource.png)

### 2. 跨人耳泛化能力、弥散粉噪扫描与零误报负对照
![CIPIC 360 泛化、信噪比扫描与负对照](benchmark/results/fig2_cipic_360_and_snr.png)

### 3. 抗强叠层视觉朝向追踪与实时延迟预算
![抗叠层视觉追踪与端到端处理延迟](benchmark/results/fig3_overlay_and_latency.png)

| 公开 CIPIC 基准测试项（12 名真人受试者） | 实测结果（`v1.4.3.0`） | 说明 |
|---|---|---|
| **前后对侧同步双脉冲**（`-45°` 前左 + `+135°` 后右，`0°` 静止） | 基线坍缩居中 **`90.0%`** → 本系统 **`57/57 (100.0%)`**，中位 `5.0°` | 纯音频零抓屏 `audio_only_generic` |
| **双侧后方声源**（`-135°` 与 `+135°`，`0°` 静止） | 基线坍缩居中 **`90.2%`** → 本系统 **`51/51 (100.0%)`**，中位 `5.0°` | 纯音频零抓屏 `audio_only_generic` |
| **6 名严格未见真人 · 静止态（`0°`，群体通用模板）** | `13.9%` 覆盖 · **`246/266 (92.48%)`** · 中位 `4.5°` | 耳廓失配时主动拒识不胡猜 |
| **6 名严格未见真人 · 静止态（`0°`，个性化 28 频带校准）** | **`47.6%` 覆盖（3.4×）** · **`894/914 (97.81%)`** · 中位 **`1.0°`** | 验证本地耳机/HRTF 校准的价值 |
| **6 名严格未见真人 · `+22°` 自然扫视（跨模态融合）** | **`35.2%` 覆盖（2.5×）** · **`629/659 (95.45%)`** · 中位 `7.0°` | 运动学有效弥补跨人耳 HRTF 差异 |
| **弥散粉噪信噪比扫描**（Clean / `+12` / `+6` / `+3` / `0 dB`） | 全 5 档 **`172/172 (100.0%)`** 半球准确 | 强噪声下优雅退避、零乱报 |
| **6 项扰动压测**（`44.1 / 48 / 96 kHz`、左右镜像、`±1 dB` 偏置） | **`362/362 (100.0%)`** · 严格左右镜像对称 | 零错半球 |
| **严格负对照**（单声道 / 零相位纯摆位 / 居中突发声 / 非罗盘 UI） | **`0/90`** · **`0/125`** · **`0/90`** · **`0/60`** | **`0.00%`** 误触发 |
| **重度同心圆叠层追踪**（基线追踪器 vs `OverlayImmuneTracker`） | `11.2%` 锁定（`41.9°`）→ **`100.0%` 锁定（中位 `0.23°`）** | 程序化旋转底图 + 高亮同心圆 |
| **实时单帧处理延迟**（`30 Hz` 预算 `33.3 ms`） | 纯音频 **`0.53 ms` p50**（`0.79 ms` p95）· 视觉+音频 **`2.59 ms` p50**（`3.05 ms` p95） | C# DSP `0.10 ms` + Py 融合 `0.43 ms` + 视觉 `2.06 ms` |

### 已知局限（主动披露）
- **HRTF 个体差异**：静止态双耳前后分辨取决于加载的模板与你当前耳机 / 空间音频渲染器（Windows Sonic、Dolby Atmos、DTS:X 等）的吻合度；建议使用 `tools/calibrate_binaural.py` 做 10–12 秒本地校准以获得最佳覆盖率。
- **高重叠静态双声源保守性**：为保证跨静音间隙（`>= 60 ms` 重确认门限）下的高准确率，两路静态声源在时频持续完全重叠时同帧双标触发偏保守。
- **部署门槛**：当前 Windows `Win+G` UWP 浮层形态需开启开发者模式旁加载，并依赖本机 Python 3.10+（`numpy`、`Pillow`）。

---

## 迭代路线

- **阶段 1（已完成）**：可插拔 `YawProvider` 解耦（`audio_only` + `visual_compass_overlay`）、场景配置档、3 套无障碍/色盲友好配色、隐私自检脚本与中英双语文档。
- **阶段 2（已完成）**：基于公开 12 人 UC Davis CIPIC 真人 HRTF（另附零下载 MIT 解析模式）的 5 套开源 `benchmark/` 自动化评测管线、100% MIT 默认双耳模板（`Engine/hrtf/binaural_profile_analytical.json`）与 3 张可视化实测对比图。
- **阶段 3（已完成）**：10–12 秒交互式本地双耳校准向导（`tools/calibrate_binaural.py` + 独立 WASAPI 采集器 `tools/LoopbackCapture.cs`）、自适应环境探测一键安装脚本（`scripts/install_dev.ps1`）与开源贡献指南（`CONTRIBUTING.md`）。

---

## 参与贡献与开源协议

欢迎无障碍用户、音频 DSP 与 Windows 开发者提交反馈或 PR，详见 [`CONTRIBUTING.md`](CONTRIBUTING.md)。
MIT License — 详见 [`LICENSE`](LICENSE) 与 [`LICENSE-Microsoft-Sample.txt`](LICENSE-Microsoft-Sample.txt)。
