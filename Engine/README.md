# Fairy Core Engine v4.3.0（解耦空间声场与可插拔朝向核心层）

## 架构概览

- **统一 8 KB 无锁共享内存协议**：
  - C# 端（UWP 浮层 + 桌面采集器共用）：`Shared/StereoIpcProtocol.cs`
  - Python 端：`Engine/ipc_shm.py`
  - `LocalState\stereo-shm.bin` Seqlock 总线（Slot 0 `FSL2` 租约、Slot 1 `FST2` 声像遥测、Slot 2 `FSF2` 单源前后、Slot 3 `FSM3` 多源轨迹与 28 频带双耳互谱、Slot 4 `FSB4` 逐轨 360° 方位）。
- **可插拔朝向提供器与场景配置档（`Engine/providers/`、`Engine/profiles/`）**：
  - `profile_loader.py`：深合并基础 `Engine/config.json` 与场景配置档（优先级：`--profile` > `FAIRY_STEREO_PROFILE` > `config.json` 的 `active_profile`）。
  - `providers/audio_only.py`（`audio_only_generic`，**默认**）：**零抓屏纯音频 360° 模式**，不初始化 GDI 抓屏，可在任意桌面应用、音视频或空间媒体流中直接运行双耳 360° 定位。
  - `providers/circular_minimap.py`（`visual_compass_overlay`）：可选只读圆形视觉罗盘朝向插件，支持在配置档中自定义归一化先验坐标。
  - 默认内置 100% MIT 解析双耳模板 `Engine/hrtf/binaural_profile_analytical.json`（可通过 `tools/calibrate_binaural.py` 在本地一键拟合个人耳机模板）。
- **桌面采集器（`Desktop/` 模块化）**：
  - `Com/WasapiInterop.cs`：只读 WASAPI 回环 + 设备切换热恢复 + 支持 2ch 立体声及标准 4.0/5.1/7.1 降混。
  - `Dsp/Fft512.cs`、`Dsp/MultiBandAnalyzer.cs`、`Dsp/MultiSourceDecomposer.cs`、`Dsp/SurroundDirectionEstimator.cs`：零分配 512 点 FFT、高采样率（最高 192 kHz）半带降采样、多频带居中突发声抑制、STFT-DUET 4 路并发声源分离与离散环绕声 Gerzon 定位。
  - `Ipc/SharedMemoryBus.cs`、`Ipc/TelemetryPublisher.cs`、`Runtime/LeaseAndSupervisor.cs`、`Runtime/SessionRunner.cs`：无锁 Seqlock 发布、命名事件优雅退出与静默通道偏置补偿（`audio.channel_bias_db`）。
- **Python 空间融合引擎（`Engine/` 模块化）**：
  - `binaural.py`、`pulse_bearing.py`：28 频带双耳耳廓 CASA Glimpse 似然、零相位差门控与周期脉冲谐波定位。
  - `fusion/kinematics.py`、`fusion/circular_tracker.py`、`fusion/multi_track.py`：零拷贝环形朝向同步缓冲、180 方位角球面运动学、72 格世界坐标贝叶斯圆周滤波与逐轨融合仲裁。
  - `vision/capture_gdi.py`、`vision/minimap_tracker.py`：缓存 `CreateDIBSection` 只读抓屏与抗叠层对数极坐标旋转追踪器。
  - `offline_tools.py`：离线多频段分析、内置自检（`--mode selftest`）与配对数据集回放（`--mode replay --dataset <dir>`）。

## 常用校验命令

```powershell
# 1. 桌面采集器自检
.\Desktop\StereoCapture.exe --selftest

# 2. Python 引擎与配置档自检
python -B .\Engine\fairy_core_engine.py --mode selftest

# 3. 查看内置场景配置档
python -B .\Engine\fairy_core_engine.py --list-profiles

# 4. 零抓屏纯音频探针（默认档，不依赖画面）
python -B .\Engine\fairy_core_engine.py --mode live --profile audio_only_generic --duration 2.0

# 5. 可选视觉罗盘只读探针（桌面 0 误锁验证）
python -B .\Engine\fairy_core_engine.py --mode live --profile visual_compass_overlay --duration 4.5
```
