# 第三方组件及数据来源

本项目的上游代码由 Dr-hydra 以 [AGPL-3.0-only](LICENSE) 发布；本 fork 的修改部分同样以 AGPL-3.0-only 发布，此许可不改变下列组件的授权。上游项目：[Dr-hydra/Endfield-Card-Game-Tool](https://github.com/Dr-hydra/Endfield-Card-Game-Tool)（v0.2.6）；本 fork 仓库：[ICW-k/Endfield-Card-Game-Tool-fork](https://github.com/ICW-k/Endfield-Card-Game-Tool-fork)。相对上游的改动见 [FORK_NOTES.md](FORK_NOTES.md)。

## 随应用分发

| 组件 | 来源、版本及许可 |
| --- | --- |
| HyperDou-Net 1.0 | © 2026 ysyms。[模型卡及 MIT 标签](https://huggingface.co/ysyms/HyperDou)、[原许可证](licenses/HyperDou.txt)、[参考实现](https://github.com/ysyms/HyperDou/tree/3fb4eb91e401f375e9550fdd7de6428371aa7f7e)。上游 README 另说明用于学术和开源研究。 |
| HyperDou-Max 1.0（`Models/max`，可选附加包） | 同上，MIT。[权重](https://huggingface.co/ysyms/HyperDou)（`hyperdou_net_v1.0_bf16.pt`、`yomi_ftt_v1.0.pt`、`search_value_v1.0.pt`）、上游 `hyperdou` Python 包，以及按上游 Rust 源码本地编译的 `doudizhu_rs.pyd`（Windows x64，Python 3.12）。`max_sidecar.py` 为本 fork 新增的本地 JSON 行协议桥接进程（源码见仓库 `max_sidecar/`）。不含 PyTorch，也不分发 `python.txt`：运行时由环境变量 `HYPERDOU_PYTHON`、`Models/max/python.txt`（由用户本机运行 `Setup-MaxRuntime.ps1` 生成或手填）或内嵌 `Models/max/python/python.exe` 指定的 Python 3.12 + torch 提供，缺失时应用自动退回 HyperDou-Net。 |
| DouZero-WP / DouZero-ADP ONNX 权重（`Models/douzero_WP`、`Models/douzero_ADP`，随绿色版主包分发） | [DouZero](https://github.com/kwai/DouZero/tree/718a5c920bf3361e34178a38f3b80458e176b351) 与 [palemoky/douzero-baselines 转换件](https://huggingface.co/palemoky/douzero-baselines/tree/57b3914046c2a0877016b8b8830fd07cf5b0ba08/models_onnx)，标注 Apache-2.0，见[许可全文](licenses/DouZero-APACHE-2.0.txt)。每个目录含 `landlord.onnx`、`landlord_up.onnx`、`landlord_down.onnx`，供天弈残局推演模式生成候选与推演；删除这两个目录后应用自动退回 HyperDou-Net 先验。 |
| Microsoft.ML.OnnxRuntime 与 Managed | 1.32.0，CPU，© Microsoft Corporation。[MIT](https://github.com/microsoft/onnxruntime/blob/main/LICENSE)。安装目录含 ONNXRuntime.txt 和 ONNXRuntime-NOTICES.txt。 |
| OpenCvSharp4 及 runtime.win.slim | 4.14.0.20261127，© shimat 及贡献者。[Apache-2.0](licenses/OpenCvSharp.txt)，[源码](https://github.com/shimat/opencvsharp/tree/d8daff7a1f66c08a28f2eaf7971c35fe45843d37)。包含 [OpenCV](https://opencv.org/license/) 精简模块，OpenCV 4.5.0 以后主项目采用 Apache-2.0。内含其他组件保留原许可。 |
| Microsoft.Windows.SDK.NET.Ref | 10.0.19041.57，© Microsoft Corporation。Microsoft.Windows.SDK.NET.dll 和 WinRT.Runtime.dll 由 Windows 目标框架引用引入，见 [SDK 许可](https://aka.ms/WinSDKLicenseURL)、[C#/WinRT MIT 文本](licenses/CsWinRT.txt)。 |
| System.Numerics.Tensors | 9.0.0，© Microsoft Corporation，MIT。安装目录包含该包的许可证和第三方声明。 |
| Microsoft.Windows.CsWin32 | 0.3.259，编译时生成互操作声明，© Microsoft Corporation，[MIT](licenses/CsWin32.txt)。安装目录含相应 NOTICE。 |
| Inno Setup 6 | 安装器由 Jordan Russell 和 Martijn Laan 的 [Inno Setup](https://jrsoftware.org/isinfo.php) 构建，见[许可](licenses/InnoSetup.txt)。简体中文消息来自[上游](https://github.com/jrsoftware/issrc/blob/d65fe00f2fbe05acad95cf810c3b28b5402853a4/Files/Languages/ChineseSimplified.isl)。本 fork 不发布安装版，仅保留 `installer/` 源码。 |

模型源文件为 [hyperdou_net_v1.0_bf16.pt](https://huggingface.co/ysyms/HyperDou/blob/df1e16ebd09de7054aa8a0fac233fa84932fc71f/hyperdou_net_v1.0_bf16.pt)。构建脚本读取 eval_ema，展开可见历史的注意力计算，导出 ONNX opset 18。能精确还原的参数以 BF16 存储，执行前转换为 FP32。原始训练检查点、仿真器、搜索引擎和训练工具均不随应用分发。

## 音频来源

- `Music` 目录包含三首音乐，曲目编号对应[斗地主音效板](https://jarryherr.github.io/doudizhu-soundboard/)中的紧张对局（`m006.mp3`）、胜利（`m007.mp3`）和失败（`m004.mp3`）。
- `Soundboard` 目录包含来自 [JarryHerr 的斗地主音效板](https://jarryherr.github.io/doudizhu-soundboard/)（[站点仓库](https://github.com/JarryHerr/doudizhu-soundboard)）的 128 个报牌与提示片段、32 个闲聊片段和 7 个牌桌与结算音效。两个目录随绿色版主包分发。音频素材的权利归各自权利人所有，不适用本项目的代码许可。

## 开发与设计参考

- 上游项目 [Dr-hydra/Endfield-Card-Game-Tool](https://github.com/Dr-hydra/Endfield-Card-Game-Tool) v0.2.6（AGPL-3.0-only）：本 fork 的识别、规则引擎、WPF 界面、录像回放、云端决策与构建脚本均基于上游实现修改。
- [HyperDou](https://github.com/ysyms/HyperDou/tree/3fb4eb91e401f375e9550fdd7de6428371aa7f7e)（MIT）：HyperDou-Net 1.0 与 HyperDou-Max 1.0 的模型、上游 Python 包与 Rust 源码；`tools/PrepareModels.ps1` 与 `tools/export_hyperdou.py` 据此导出 ONNX。
- [DouZero](https://github.com/kwai/DouZero/tree/718a5c920bf3361e34178a38f3b80458e176b351) 与 [palemoky/douzero-baselines](https://huggingface.co/palemoky/douzero-baselines/tree/57b3914046c2a0877016b8b8830fd07cf5b0ba08/models_onnx)（Apache-2.0）：天弈残局推演所用 DouZero-WP / ADP ONNX 权重，见上表。
- WPF 界面独立绘制，信息层级参考 [endfield-ui-skill](https://github.com/hhikr/endfield-ui-skill)。没有打包该项目的模板、字体、素材或游戏资源。
- 识别特征为本地观测字形经归一化后的数值统计。录像、玩家截图、昵称和 UID 均不随仓库、绿色版或附加包共享。
- 游戏及其相关商标、美术归各自权利人所有。本工具是独立社区项目，与游戏发行方无隶属关系。

## 本项目修改

本 fork 相对上游 v0.2.6 的修改文件与内容见 [FORK_NOTES.md](FORK_NOTES.md)。修改部分同样以 AGPL-3.0-only 发布。
