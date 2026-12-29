# FORK_NOTES — 相对上游 v0.2.6 的改动

- 上游：<https://github.com/Dr-hydra/Endfield-Card-Game-Tool>，基线提交 `450499a`（v0.2.6，2026-12-23，AGPL-3.0-only）
- 本 fork：<https://github.com/ICW-k/Endfield-Card-Game-Tool-fork>
- 许可：沿用 AGPL-3.0-only，修改部分同样以 AGPL-3.0-only 发布；第三方组件与权重见 [THIRD-PARTY.md](THIRD-PARTY.md)

## 产品口径（默认行为）

- 默认本地引擎：**HyperDou-Net 1.0 + 正式清手保护**（合法动作能一次出完整手牌时直接出牌，不再询问模型）。
- 天弈三模式（均衡 / 棋力 / 抢分）：残局推演复核器，依赖 `Models/douzero_WP`、`Models/douzero_ADP`，缺失时退回 HyperDou-Net 先验；旧版 48 局评测已作废，视角修复后未做正式胜率重测。
- Max 两模式：实验模式，保留在界面中；**当前 Max 默认候选评估已收口**，1,000 副确认单席胜率差 +0.10pp（95% 区间约 [−0.10, +0.33]pp），不足以支持其延迟/部署成本，默认仍用 HyperDou-Net。
- 联合解码 `hyper_joint`：实现保留在评测代码与 Arena 实验 spec，产品侧不暴露开关，默认不启用。

## 相对上游修改的文件

### Core（`src/Endfield.CardGame.Core/`）
- `HyperDouPolicy.cs`：新增正式清手保护（`Choose` 开头、模型推理前）；新增联合解码 `ChooseJoint`（`jointDecode: true` 或 Arena spec `hyper_joint` 才启用，默认关闭；`Trace.Clone()` 复用历史观测，保留清手保护与预算/取消逻辑）。
- `Decisions.cs`：产品侧不暴露联合解码开关，只保留正式清手保护。
- `TianyiPolicy.cs`：天弈残局推演（DouZero-WP / DouZero-ADP ONNX，暗牌确定性采样、炸弹感知评分与预算上限）。
- `MaxPolicy.cs`、`HybridMaxPolicy.cs`：HyperDou-Max sidecar 进程管理（后台加载/预热、异常回退与重启、超时取消）；`Runtime()` 依次探测 `HYPERDOU_PYTHON`、`Models/max/python.txt`、`Models/max/python/python.exe`。
- `SingleSeatScoring.cs`、`Simulator.cs`、`Heuristics.cs`、`LocalPolicy.cs` 等：单席胜负/得分统计与模拟评测支持（完整差异以 `git diff 450499a` 为准）。

### Vision（`src/Endfield.CardGame.Vision/`）
- `Layout.cs`：新增 `Aspect` 与 `FrameRegion()`，把更高/更宽的窗口居中裁成 16:9 区域识别与点击。
- `Recognizer.cs`、`CardReader.cs`、`GlyphReader.cs`、`WindowCapture.cs`、`VideoReader.cs`：中英文画面与 Pass/Stand/Forfeit 识别、录像回放相关调整。

### WPF 主程序（`src/Endfield.CardGame/`）
- `SettingsPanel.xaml(.cs)`、`Preferences.cs`：本地引擎六项下拉（含 Max 两项）与持久化、Max 可用性状态显示。
- `MainWindow.xaml(.cs)`、`Session.cs`、`Overlay.cs`、`TableDisplay.cs`、`TableAudio.cs`、`SoundPanel.xaml(.cs)`：引擎标签、`decision` 日志字段（engine/detail）、界面与声音细节。
- `Languages/zh.xaml`、`Languages/en.xaml`：新增模式与状态文案。

### 评测工具（`tools/ReplayCheck/`）
- `Arena.cs`：候选新增 `max_wp`、`max_adp`、`max_bp`、`hyper_joint`，扩展 Max 统计输出与引擎身份校验。
- `FinishProbe.cs`：一次性探针 `probe-finish`（清手检查）与 `probe-joint`（联合解码核对）。
- `Program.cs`、`ArenaCheck.cs`、`ArenaFork.cs`、`ArenaRecords.cs`：参数、四变体采集与结果校验调整。

### 测试（`tests/`）
- 新增 `TianyiTests.cs`、`MaxPolicyTests.cs`、`MaxPolicyLifecycleTests.cs`、`Top23Tests.cs`；扩充 `AspectTests.cs`、`CoreTests.cs` 等。
- 当前源码 `dotnet test Endfield.CardGame.slnx -c Release` 共 **163 项通过**（Core/UI 152 项，Cloud 11 项，0 失败；.NET SDK 9.0.203，2026-12-29 实测）。

### 构建与打包
- `tools/Publish.ps1`：新增 `-IncludeSearch`（打包 DouZero-ADP/WP）与 `-IncludeMax`（打包 `Models/max`）；`-IncludeMax` 只暂存 `max_sidecar/python.txt.example` 与 `Setup-MaxRuntime.ps1`，**不再复制任何个人 `python.txt`**；新增暂存区负载校验。
- `installer/Endfield.CardGame.iss`：`AppId`/`ProjectUrl`/`AppPublisher` 改为本 fork；运行时检测与下载引导由 .NET 10 改为 **.NET 9**。本 fork 不发布安装版，仅保留源码。
- `tools/PrepareModels.ps1`、`tools/export_hyperdou.py`：模型准备与 ONNX 导出沿用上游脚本（按需 `-IncludeBaseline` 下载 DouZero）。

## 新增文件

| 路径 | 说明 |
| --- | --- |
| `max_sidecar/max_sidecar.py` | HyperDou-Max 本地 Python 后台进程（JSON 行协议），接收 `seat/hand/counts/legal` 等请求并调用上游 `hyperdou` 包。 |
| `max_sidecar/python.txt.example` | `Models/max/python.txt` 的注释示例，不含任何真实路径。 |
| `tools/Setup-MaxRuntime.ps1` | 探测/创建带 torch 的 Python 3.12 运行时，并在本机生成 `Models/max/python.txt`（可用 `-CreateVenv` 自动建 `.venv` 并安装 `torch==2.7.0` CPU 版）。 |
| `licenses/DouZero-APACHE-2.0.txt` | 随主包分发的 DouZero-WP / DouZero-ADP ONNX 权重所用 Apache-2.0 全文。 |
| `FORK_NOTES.md` | 本文件。 |

## 文档与仓库配置
- `README.md`：改为 fork 发布说明（下载指向本 fork Release、.NET 9、六引擎说明、Max 收口结论、Max 附加包与 `Setup-MaxRuntime.ps1` 用法、上游渠道标注、AGPL 声明）。
- `THIRD-PARTY.md`：新增 DouZero-WP/ADP 随包分发声明；更新 HyperDou-Max 行（`max_sidecar.py`、不分发 `python.txt`/PyTorch）；补充参考来源与本 fork 修改说明。
- `.gitignore`：在上游基础上追加 `*.pyd *.dll *.exe *.pdb *.mp3 *.wav *.zip *.7z *.bmp *.csv python.txt Models/max/python.txt Models/max/.venv/ Models/max/python/`。

## 不随仓库分发的内容

- 构建产物（`bin/`、`obj/`、`artifacts/`）、模型权重（`*.onnx`、`*.pt`、`*.pyd`）、绿色版目录、音频（`Music/`、`Soundboard/`）、评测原始数据与日志（`bench/`、`review*/`、`_refs/`）以及本机运行文件 `Models/max/python.txt` 均不入库。二进制与模型通过 GitHub Release 的绿色版主包与 Max 附加包分发。
