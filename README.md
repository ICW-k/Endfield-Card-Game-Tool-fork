# 天弈斗地主助手（环带斗牌助手 fork）

《明日方舟：终末地》环带斗牌的 Windows 悬浮助手。通过游戏窗口画面识别手牌和公开出牌，在牌桌上显示建议、余牌和最近行动。默认仅提示，支持本地离线推理。

> 本项目是 [Dr-hydra/Endfield-Card-Game-Tool](https://github.com/Dr-hydra/Endfield-Card-Game-Tool) v0.2.6 的修改版 fork，沿用上游代码并以 [AGPL-3.0-only](LICENSE) 发布。相对上游的改动见 [FORK_NOTES.md](FORK_NOTES.md)，第三方组件与模型来源见 [THIRD-PARTY.md](THIRD-PARTY.md)。上游作者的交流与赞助渠道见文末「交流与许可」。

[最新版本](https://github.com/ICW-k/Endfield-Card-Game-Tool-fork/releases/latest) · [快速开始](#快速开始) · [常见问题](#常见问题) · [反馈问题](https://github.com/ICW-k/Endfield-Card-Game-Tool-fork/issues) · [构建与验证](#构建与验证)

## 下载 v0.2.6（fork 发布）

| 文件 | 大小 | 说明 |
| --- | ---: | --- |
| **[绿色版主包](https://github.com/ICW-k/Endfield-Card-Game-Tool-fork/releases/download/v0.2.6-tianyi.2/Tianyi-Doudizhu-Assistant-v0.2.6-portable-win-x64.zip)** | 约 86 MiB（解压后约 160 MiB） | 完整解压到独立目录，运行 `Endfield.CardGame.exe`。请保留 `Models`、`Music`、`Soundboard` 文件夹和所有 DLL。 |
| **[HyperDou-Max 附加包](https://github.com/ICW-k/Endfield-Card-Game-Tool-fork/releases/download/v0.2.6-tianyi.2/Tianyi-Doudizhu-Assistant-v0.2.6-max-addon.zip)** | 约 49 MiB（解压后约 57 MiB） | 可选，仅用于两种 Max 实验模式，见下文「Max 附加包」。 |
| [SHA256SUMS.txt](https://github.com/ICW-k/Endfield-Card-Game-Tool-fork/releases/download/v0.2.6-tianyi.2/SHA256SUMS.txt) | — | 校验和。 |

主包内置 HyperDou-Net 1.0、DouZero-ADP / DouZero-WP 残局推演模型和 CPU 推理库，解压即可使用，**不需要** Max 附加包。本 fork 不发布安装版 EXE；`installer/` 目录只保留 Inno Setup 源码，可按需自行构建。GitHub 发布页中的 `Source code` 仅供开发者构建。

本次 `v0.2.6-tianyi.2` 相对 `v0.2.6-tianyi.1`：新增**搭档辅助**（弱搭档警示、搭档手牌速记小窗、仅提示模式的「主动出牌」提示，见下文）；修复手牌 `10` 漏检、王牌误读与牌局记录卡滞（持续不一致时自动重锚）；重锚后的部分局会携带此前已统计的出牌/炸弹/回合数；以及非 16:9 回放预览、操作条位置归一化、搭档小窗避让右栏等界面修复。完整改动见 [FORK_NOTES.md](FORK_NOTES.md)。

- **运行环境**　Windows 10 版本 2004 或更高版本、Windows 11，x64。缺少依赖时请安装 [.NET 9 桌面运行时 x64](https://dotnet.microsoft.com/zh-cn/download/dotnet/9.0) 和 [Microsoft Visual C++ x64 运行库](https://learn.microsoft.com/zh-cn/cpp/windows/latest-supported-vc-redist)。
- **启动权限**　助手启动时会请求管理员权限，以便向同样以管理员身份运行的游戏发送鼠标输入。当前发布包未做代码签名，请从本仓库下载。
- **更新**　先退出旧版。绿色版建议解压到新目录。设置仍沿用上游目录 `%LOCALAPPDATA%\Dr-hydra\EndfieldCardGame`，与上游版本共用当前 Windows 用户的设置。

## 快速开始

支持中英文游戏画面识别。可点主窗口右上角的 **English / 中文** 即时切换语言，选择会自动保存。首次使用时，中文系统显示中文，其他系统显示英文。切换助手语言不会更换语音包或游戏语言。

**English** · Select **English** in the top right to switch the interface and overlay. Your choice is saved. Use **Connect** for a live game or **Open replay** for a local video. Start with **Hints** to check recognition. **Auto play** controls the mouse for one game. **Start series** also handles matchmaking. Use **Pause** to take over.

The bundled voices are in Chinese. Recognition has been checked against Chinese and English replays. The assistant recognizes both **Stand** and **Forfeit** as passes during play. In **History**, use `You`, `Left`, `Right`, `SJ` (small joker), `BJ` (big joker) and `Pass`.

1. 打开游戏并进入活动主页，建议使用 **16∶9 无边框窗口**（16∶10 等更高或更宽的窗口会自动按居中的 16∶9 区域识别和点击，无需改分辨率）。首次使用可先在训练模式核对识别结果。
2. 启动助手，在「对局」页选择 `Endfield`，点击「连接游戏」。切回游戏即可看到悬浮层。
3. 按需选择操作方式。自动模式会移动系统鼠标，想自己操作时，先点悬浮条的「暂停」。

| 你想做什么 | 操作 |
| --- | --- |
| 只看建议 | 保持「仅提示」。黄色标记指向推荐牌，左右面板显示出牌记录和余牌统计。 |
| 看模型首选但仍自己出牌 | 保持「仅提示」，点操作条模式按钮切到「主动出牌」。模型本意是过牌时，额外列出非过牌首选 ①②③ 与概率；出不出由你决定，不会自动点击。详见「搭档辅助」。 |
| 自动打完当前局 | 点击「开启本局自动」。助手会处理叫抢、逐张选牌、核对、出牌和过牌，结算后停止。 |
| 连续打几局 | 在「局数」填入正整数，点「开始连打」，然后切回游戏。助手会选择三人环带斗牌、匹配并在结算后续局，达到局数后停止。 |
| 复盘本地录像 | 点「打开录像」。可以暂停、倍速、拖动进度和查看叠加层。回放不会发送鼠标输入。 |

连打开始时，正在进行的一局计入总数，已停留在结算页的上一局不计。中途离场会暂停，该局不计作完成。切出游戏也会暂停自动操作，切回后可在悬浮条上恢复。

![环带斗牌助手对局页，包含游戏窗口选择、录像入口、局数、决策和牌桌概览](docs/main-window.png)

## 本地引擎与天弈搜索

「设置 → 出牌决策 → 本地引擎」可选六种离线模式，均在本地 CPU 运行，切换到极速/天弈模式立即生效；Max 模式在后台加载，期间先用极速应答，就绪后自动切换（约 8–15 秒），不会阻塞叫抢或出牌：

| 模式 | 说明 |
| --- | --- |
| 极速 · HyperDou-Net（默认） | HyperDou-Net 1.0 先验，外加**正式清手保护**：轮到自己且已有合法动作能一次出完整手牌时，直接选择该动作，不再询问模型。单步约 30–50 ms，是目前最稳的模式。 |
| 均衡 · 天弈残局搜索 | 剩牌 ≤16 张时，用暗牌确定性采样 + DouZero-WP 推演复核先验，只有推演以明显优势否决才改写，默认单步预算上限 0.9 秒。 |
| 棋力 · 天弈残局推演 | 同上，剩牌 ≤20 张，改用 DouZero-ADP 推演，默认单步预算上限 1.4 秒。 |
| 抢分 · 天弈炸弹感知 | 在棋力基础上按炸弹倍数加权评分并多给一个候选，默认单步预算上限 1.6 秒。 |
| 强力 · HyperDou-Max 胜率搜索（实验） | 调用 HyperDou 官方完整搜索（Yomi-FTT 算牌 + 精确残局），默认等待回包上限 4 秒，首次加载和回退可能额外耗时。 |
| 强力 · HyperDou-Max 抢分搜索（实验） | 同上并开启中盘 DAG 与 ADP 估值（按炸弹倍数/期望得分优化），默认等待回包上限 4 秒，偶发更长。 |

中间三种是实验模式，定位为**残局推演复核器**，需要程序目录下的 `Models/douzero_ADP`、`Models/douzero_WP`（主包已随附，`tools/Publish.ps1 -IncludeSearch` 会一并打包）；文件缺失时自动退回 HyperDou-Net 先验。旧版 48 局评测（54.17% / 54.17% / 50.00%）来自推演视角修复之前的实现，已作废，不再引用；视角修复后未做正式胜率重测，目前没有证据表明它们稳定优于先验，看重速度或稳定时保持默认的极速模式即可。表中的秒数是默认预算上限，实际耗时随 CPU 与局面变化。引擎标签会显示引擎、耗时与推演信息，完整候选评分写入会话日志的 `decision` 记录。

最后两种 Max 模式运行 HyperDou 官方完整搜索，但它是 PyTorch + Rust 扩展，所以以一个本地 Python 后台进程（`Models/max/max_sidecar.py`，JSON 行协议）的形式工作，需要 `Models/max`（三份官方权重、上游 `hyperdou` 包与本地编译的 `doudizhu_rs.pyd`，约 57 MB，见「Max 附加包」；`tools/Publish.ps1 -IncludeMax` 会一并打包）以及一个带 PyTorch 的 Python 3.12：用环境变量 `HYPERDOU_PYTHON` 指定，或运行 `tools/Setup-MaxRuntime.ps1` 生成 `Models/max/python.txt`。发布包**不包含** PyTorch，也不包含任何人的 `python.txt`。

**Max 收口结论**：当前 Max 版本的默认候选评估已收口。1,000 副同牌确认（种子 2026122931–2026122950，每种子 50 副；对照为默认极速）中，Max 胜率版单席胜率 53.600%、对照 53.500%，单席胜率差 +0.10 个百分点，常用 95% bootstrap 区间约 [−0.10, +0.33] 个百分点，未建立足以支持其延迟与部署成本的收益。默认维持 **HyperDou-Net（含正式清手保护）**，不追加 Max 样本，也不宣称所有 Max/搜索方法永远无效；Max 抢分版的实机得分收益尚未验证。Max 仍作为实验模式保留，叫抢仍由极速处理；默认等待回包上限为 4 秒，异常时会尝试使用极速，首次加载和回退可能额外耗时。连接游戏或切换模式时会在后台加载；加载期间和异常回退时自动使用极速并显示实际引擎，进程退出或超时后会在后台重启。

联合解码（`hyper_joint`）的实现仅保留在评测代码与 Arena 实验 spec 中作可复现记录，产品侧不暴露开关，默认不启用。

### Max 附加包

主包不含 `Models/max`。需要实验 Max 模式时：

1. 把主包完整解压到独立目录（例如 `Tianyi-Doudizhu-Assistant-v0.2.6\`）。
2. 解压 Max 附加包，把其中的 `Models\max` 合并到主包目录的 `Models\max`，把 `Setup-MaxRuntime.ps1` 放到主包目录（与 `Endfield.CardGame.exe` 同级）。
3. 自备 Python 3.12 x64（附加包不含 Python 与 PyTorch）。在主包目录打开 PowerShell 运行：

```powershell
powershell -ExecutionPolicy Bypass -File .\Setup-MaxRuntime.ps1
```

脚本会依次探测 `HYPERDOU_PYTHON`、已有的 `Models\max\python.txt`、`py -3.12`、PATH 中的 `python` 等，验证 `import torch` 通过后把解释器路径写入本机 `Models\max\python.txt`。加 `-CreateVenv` 会自动在 `Models\max\.venv` 创建虚拟环境并安装 `torch==2.7.0`（CPU 版）。也可以不用脚本，自行设置环境变量 `HYPERDOU_PYTHON` 指向已装 torch 的 `python.exe`。没有可用 Python/torch 时 Max 模式不可用，应用自动退回极速。

开发期可用 `arena` 命令复现对照（候选引擎：`hyper` `heuristic` `douzero_wp` `douzero_adp` `tianyi1` `tianyi2` `tianyi3` `hyper_joint` `max_wp` `max_adp`）：

```powershell
dotnet run -c Release --project tools/ReplayCheck -- arena artifacts/Models 12 tianyi2 hyper
dotnet run -c Release --project tools/ReplayCheck -- arena artifacts/Models 48 max_wp hyper
```

## 搭档辅助（仅拓荒者）

「设置 → 搭档辅助（仅拓荒者）」提供只提示、不改变引擎的辅助，默认开启，关闭后悬浮层立即隐藏对应元素。仅农民（拓荒者）视角生效；自动出牌仍由 HyperDou-Net + 正式清手保护决定，行为与延迟不变。

- **弱搭档警示**　统计搭档领出小牌（单张/对子/三张最大点数 ≤10，或 ≤5 张顺子 / ≤3 连对且最大 ≤10）且地主为其下家的情况：累计 2 次，或残局地主 ≤5 张时 1 次，即触发。顶栏显示 `弱搭档 ×N`、历史行高亮，操作条下方出现警示条，可一键「转主动出牌 / 开启主动出牌 / 关闭」。只提示，不暂停、不接管。
- **搭档手牌速记小窗**　农民且对局进行中显示的无激活置顶小窗（可拖动、可折叠成 48×48 方块、不抢焦点）。按点数记录地主/搭档的「最大牌」「至少」「确定」约束并自动反推；最大牌快捷项取自当前余牌、只列到 9；黄底=你确定、黄框=推算、红=冲突；`—` 只撤销最大牌约束，`清空` 恢复全部默认。记录只保存在本机，不写入日志，也不上传。
- **仅提示模式的「主动出牌」**　操作条模式按钮在 仅提示 / 主动出牌 / 本局自动 间切换。主动出牌下，若模型本意是过牌，用同一遍 HyperDou-Net 权重对非过牌合法候选做受限前缀搜索（最多 24 次前向），在操作条上方列出首选 ①②③ 与概率，以及模型本意（不出 X%）。概率是同一轮 masked-softmax 的相对倾向，不是胜率；出不出由你手动决定，不会自动点击；清手保护优先，合法整手直接提示出完。

## 战术表情

在「设置 → 战术表情」勾选需要的选项，点「保存并应用」。三项默认关闭，只在本局自动或连打时生效。表情通过游戏内面板发送，牌桌上的其他人也能看到。

- **自动打招呼**　开局等待其他人出牌时发一次「你好」。
- **自动催促**　同一人思考达到设定时间后发「请快一点」，默认等 8 秒，每回合最多一次。
- **自动交流**　根据牌型、阵营和余牌张数选择表情，默认触发概率为 50%。

三项共用最短发送间隔，默认 12 秒。如果出牌轮次变化或面板未能及时确认，助手会跳过本次表情，优先处理出牌。轮到自己、手动打开表情面板、游戏失焦或暂停时不会自动发送。仅提示和录像回放也不会操作鼠标。

## 对局声音

打开「声音」，切换「启用对局声音」会立即保存并应用当前声音设置。单独调整音色或音量后，点击「保存并应用」。底栏显示开关状态。首次启动或从无声音设置的旧版升级时默认开启，手动关闭后会保持关闭。试听无需开启。连接游戏或播放录像时生效，游戏切到后台、录像暂停或拖动进度时暂停。快进重建的历史行动会跳过。

- **语音包**　主包内置 128 个报牌和提示、32 个闲聊片段及 7 个牌桌和结算音效，首次启动即可离线使用。文件缺失时会读取本机缓存，也可点击「补全语音包」从 [斗地主音效板](https://jarryherr.github.io/doudizhu-soundboard/) 仅下载缺失片段，存放在 `%LOCALAPPDATA%\Dr-hydra\EndfieldCardGame\Soundboard`。
- **分座位报牌**　本人、左家和右家分别可选自动、男声、女声或静音。自动按通用、男声、女声顺序选取。指定音色缺失时尝试通用语音。座位静音只关闭该座位语音。叫抢、牌型与过牌、余牌提醒、牌桌特效、录像声音均可单独开关。
- **随机闲聊**　默认关闭。开启后，普通出牌且没有余牌提醒或结算时，按设置的概率在报牌后接一句闲聊，默认 20%，两次触发间隔至少 12 秒。各回合的语音可以同时播放，新报牌不会打断上一句。每一手仍先报牌，再接余牌提醒或闲聊。
- **对局与结算音乐**　整局循环内置的第一首「紧张对局」音乐，确认胜负后播放一次对应的胜利或失败音乐，回到大厅或进入下一局后恢复循环。可在下拉框中分别选曲、清除和试听。优先使用自选文件，其次是自定义音效包，最后是程序目录下的 `Music` 内置曲目。语音、特效和音乐音量独立调节。

### 自定义音效包

选择本地目录，按下表命名。支持 MP3、WAV、M4A 和 WMA，实际播放取决于系统解码器。只需放入要替换的片段，自定义通用语音也会覆盖内置包的对应男女声。文件保留在原目录，修改后重新保存声音设置即可刷新。

| 用途 | 相对路径示例 |
| --- | --- |
| 单张、对子、三张 | `男声/3.mp3`、`女声/小王.wav`、`男声/对10.mp3`、`女声/三个K.mp3` |
| 组合牌 | `通用/三带一.mp3`、`通用/三带一对.mp3`、`男声/顺子.mp3`、`女声/连对.mp3`、`女声/飞机.mp3`、`男声/四带二.mp3`、`男声/四带两对.mp3`、`通用/炸弹.mp3`、`通用/王炸.mp3` |
| 叫抢、过牌和提醒 | `男声/叫地主.mp3`、`女声/不叫.mp3`、`男声/抢地主.mp3`、`女声/不抢.mp3`、`通用/过牌.mp3`、`男声/剩一张.mp3`、`女声/剩两张.mp3` |
| 随机变体 | `女声/闲聊#1.mp3`、`女声/闲聊#2.mp3`，其他片段也支持 `#` 后缀 |
| 特效 | `特效/发牌.wav`、`特效/出牌.wav`、`特效/炸弹.wav`、`特效/胜利.wav` |
| 对局与结算音乐 | `紧张对局.mp3`、`胜利音乐.mp3`、`失败音乐.mp3`，也可使用本地文件名 `m006.mp3`、`m007.mp3`、`m004.mp3` |

也可在目录根部放置可选的 `pack.json`，用相对路径覆盖同名映射。语音和特效随机选播，音乐取每项第一首可用曲目。三首音乐已随程序分发，语音补全只处理语音和音效。

```json
{
  "男声.对3": ["clips/pair3.wav"],
  "女声.闲聊": ["clips/a.mp3", "clips/b.mp3"],
  "音乐.Tense": ["music/theme.mp3"],
  "音乐.Win": ["music/win.mp3"],
  "音乐.Lose": ["music/lose.mp3"]
}
```

## 录制悬浮层

在「设置」勾选「允许录制悬浮层」，使用窗口采集并在录屏软件中选择显示器采集。切换到可见区域截屏时，助手会自动从录制画面中隐藏，避免悬浮层干扰识别。

## 决策与隐私

- **本地 AI**　默认使用 HyperDou-Net 1.0，在 CPU 上离线运行，无需配置密钥。模型叫分为正时争夺，零分时放弃。首次叫抢沿用原逻辑。确认本人已参与争夺、同一手牌再次轮到自己时，如果两家都已争夺，助手将这两次争夺合并为一次 1 分叫牌交给模型评估。模型可选放弃、2 分或 3 分。轮到自己且已有合法动作能一次出完整手牌时，正式清手保护直接出牌，不再经过模型。仅提示模式的「主动出牌」提示复用同一权重做受限前缀搜索，不增加模型、不上传额外数据；搭档手牌速记只保存在本机。
- **云端 AI**　在「设置」填写接口地址、协议、模型名和密钥。支持 Chat Completions 和 Responses，服务须支持严格 JSON Schema。可用虚构牌局测试兼容性。云端失败时会暂停，不会自动切换模型。
- **数据范围**　云端仅接收决策需要的手牌、公开局面和候选动作，不上传画面、昵称或 UID。密钥按服务地址保存在 Windows 凭据管理器。使用前请核对服务商的数据政策与费用。
- **出牌节奏**　每个本人回合在首次选牌或过牌前随机等待 500–1500 毫秒。可在设置中修改范围，两项都填 0 即可关闭。倒计时紧张时会缩短或跳过等待。

## 常见问题

| 现象 | 处理方法 |
| --- | --- |
| 找不到游戏窗口或看不到悬浮层 | 刷新窗口列表后重新连接，确认游戏在前台。独占全屏下可尝试无边框窗口。窗口采集不可用时，可在设置里改用可见区域截屏。 |
| 提示「桌面牌未读全」 | 等待出牌动画结束。若持续出现，先手动接管，再到「画面校准」框选整幅牌桌、排除黑边，按需微调出牌区。 |
| 炸弹、王炸或顺子动画遮住出牌 | 助手会等待动画结束。本人手牌和各家余数已稳定且能确认出牌时，记录来源显示「手牌差」。对手牌面未读全时继续等待，助手不会因动画重复提交。 |
| 余牌显示问号 | 中途接入或漏读后，先前的点数分布无法确认。助手会在局面可核实时继续。也可到「牌局记录」补齐开局手牌和行动。 |
| 自动操作暂停 | 检查焦点、遮挡、倒计时和实际抬起的牌。核对后点「恢复」。选择三人模式和叫抢最多补点两次，开始匹配、再来一局和正式出牌不会重复提交。 |
| Max 模式灰掉或自动回到极速 | 确认 `Models\max` 完整、已装 Python 3.12 + torch，并运行 `Setup-MaxRuntime.ps1` 或在 `HYPERDOU_PYTHON` 指定解释器。附加包不含 Python 与 PyTorch。 |

### 反馈问题

请在 [Issues](https://github.com/ICW-k/Endfield-Card-Game-Tool-fork/issues) 附上助手版本、窗口分辨率、系统缩放、出错时间和复现步骤。可从 `%LOCALAPPDATA%\Dr-hydra\EndfieldCardGame` 下的 `session-日期.jsonl` 截取对应时间段。日志包含手牌和行动，请先检查内容并隐去个人信息，不要提交密钥。日志记录可在设置中关闭。

<details>
<summary>如何读日志</summary>

- `bidDecision` 记录首次叫抢（`initial`）或再次争夺（`rebid`）、本人手牌、两家选择和最终动作。本地模式另记四档原始分数和可选分值，分数不代表胜率。
- `position` 表示已确认的牌局变化。双排顺子、连对和飞机会合并识别，再按减牌张数核对。`rows` 记录读到的两排点数。
- `observation` 表示临时识别问题，`candidateRows` 是未确认的点数候选。`pause` 表示助手已暂停。
- `input` 表示输入尝试。`Attempt` 为尝试次数，`Parked` 表示是否已发出移开光标的操作。是否成功出牌要看后续的画面确认。

</details>

## 构建与验证

[规格书](Skydive/斗地主悬浮助手规格书-v2.md) · [回放标注](Skydive/斗地主回放标注.json) · [第三方组件与模型来源](THIRD-PARTY.md)

当前源码 `dotnet test Endfield.CardGame.slnx -c Release` 通过 205 项自动化测试（Core/UI 194 项，Cloud 11 项，0 失败）；上游 v0.2.6 发布时为 126 项。三局中英文录像标注数据共 87 次行动，覆盖座位、牌面、余数和播报事件。录像和模拟输入无法覆盖所有实机环境，画面遮挡、非标准宽高比和游戏更新仍可能造成误识别。

<details>
<summary>从源码构建 Windows x64 版本</summary>

使用 .NET 9 SDK 和 PowerShell 7。构建安装器还需要 Inno Setup 6。仅从原始权重转换模型时需要 Python，以下以 Python 3.12 为例。若已有转换好的模型，放在 `artifacts/Models/hyperdou.onnx`，可跳过 Python 和模型准备步骤。

```powershell
python -m venv artifacts/build-env
$python = "artifacts/build-env/Scripts/python.exe"
& $python -m pip install torch==2.7.0 --index-url https://download.pytorch.org/whl/cpu
& $python -m pip install numpy==2.2.5 onnx==1.18.0 onnxruntime==1.26.0
./tools/PrepareModels.ps1 -Python $python
dotnet test Endfield.CardGame.slnx -c Release
./tools/Publish.ps1 -Versioned -DirectoryOnly -IncludeSearch
```

绿色版目录生成在 `artifacts/portable-0.2.6/`。`-DirectoryOnly` 只生成目录、不编译安装器（安装器源码见 `installer/`，生成在 `artifacts/installer/`）。`PrepareModels.ps1 -IncludeBaseline` 可额外下载 DouZero-ADP / DouZero-WP；`-IncludeSearch` 会把 `Models/douzero_ADP`、`Models/douzero_WP` 一并放入发布包，供天弈实验模式使用；`-IncludeMax` 会再放入 `Models/max`（HyperDou-Max 权重、上游 Python 包、本地编译的 Rust 扩展、`max_sidecar.py`、`python.txt.example` 与 `Setup-MaxRuntime.ps1`），供两种 Max 实验模式使用。`artifacts/Models/max` 中不要放个人 `python.txt`，脚本会在用户本机生成。

</details>

<details>
<summary>用本地录像复核识别与决策</summary>

原始录像不随仓库分发。以下命令先根据画面独立识别并跟踪，再与标注核对。`--simulate` 在内存中模拟导航、叫抢和本人出牌，不发送系统输入。

```powershell
$labels = "Skydive/斗地主回放标注.json"
dotnet run -c Release --project tools/ReplayCheck -- verify 202612231549.mp4 12 0 $labels A --simulate artifacts/Models
dotnet run -c Release --project tools/ReplayCheck -- verify QQ20261224-031943.mp4 12 0 $labels EN1 --simulate artifacts/Models
dotnet run -c Release --project tools/ReplayCheck -- verify QQ20261223-154028-HD.mp4 12 0 $labels B1 _ _ A --simulate artifacts/Models
```

</details>

## 交流与许可

本项目基于 [Dr-hydra/Endfield-Card-Game-Tool](https://github.com/Dr-hydra/Endfield-Card-Game-Tool) v0.2.6 修改，原项目作者为 [Dr-hydra](https://github.com/Dr-hydra)。以下为**上游作者**的渠道，与本 fork 无关：

- 上游作者 B 站：<https://space.bilibili.com/441133155>
- 上游作者 小黑盒：<https://www.xiaoheihe.cn/app/user/profile/38080236>
- 上游 QQ 群：`851586605`（上游社区）
- 上游 Discord：<https://discord.gg/F49akXaxy8>
- 上游作者赞助（完全自愿）：应用「关于」页、[爱发电](https://afdian.com/u/e9a7e6ac6fa411ed980752540025c377)、[PayPal](https://paypal.me/hydra405)、[Ko-fi](https://ko-fi.com/hydra405)

本 fork 的改动与问题反馈请走本仓库的 [Issues](https://github.com/ICW-k/Endfield-Card-Game-Tool-fork/issues) 与 [FORK_NOTES.md](FORK_NOTES.md)。

本项目为独立的非官方工具，与游戏开发商及发行商无关。请遵守游戏规则和服务条款，自行评估自动操作、误识别和账号限制等风险。作者不保证识别准确率、胜率或账号安全。

Copyright © 2026 Dr-hydra。原项目代码采用 [AGPL-3.0-only](LICENSE)；本 fork 的修改部分同样以 AGPL-3.0-only 发布，第三方组件与权重保留各自许可。
