# 尖塔队友 · Spire Crew

## 简介

尖塔队友是《杀戮尖塔 2》的联机 Mod，让大语言模型作为队友和你一起爬塔。可以自己开房带三个 AI，也可以和朋友一人带一个。

## 主要功能

**AI 队友**

每个 AI 占一个玩家位置，有自己的角色和牌组。战斗中自己出牌、用药，战斗外会选奖励、逛商店、处理事件，和大家一起投票选路。

![多人选角时加入静默猎手、储君和故障机器人](preview/team.png)

**自定义提示词**

你可以给每个 AI 单独选模型、写提示词。比如在储君的「个人策略」里写「这把硬玩铸剑，优先拿铸剑牌」，他选牌、买牌、出牌时都会参考这句话。

![储君的个人策略](preview/agent.png)

**队伍聊天与配合**

按 **Enter** 打开队聊，用 `@名字` 或 `@编号` 点名。AI 可以主动和你商量打法，等你出完牌再动手，也会根据队友的行动调整计划。

![按住 F8 看手牌，在队聊里商量谁先出牌](preview/expand.png)

**手动接管**

按 **F7**，点队友名字选「接管」，就能替它出牌、选奖励。点「交还」让 AI 继续打。也可以用 **Ctrl + F6** 来回切换。

**联机增强（无需 AI）**

按住 **F8** 查看全队手牌和费用，血条旁的金色菱形标出协作增益。打开地图就能看到每个人投了哪条路。

![地图左侧显示队友的投票](preview/votes.png)

*截图来自游戏内测试房间。图中的 mock 是模拟玩家，对白和部分状态是预设的。*

## 使用说明

全队[订阅 Steam 工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3863522536)并启用 Mod。房主和加入房间的玩家都能添加 AI。

**只有带 AI 的人需要下载启动包。** 请自备能使用 Codex 的 OpenAI 账号和额度，也可以接入兼容的模型网关。

[下载一键启动包（Windows x64）](https://github.com/Kyuuon/SpireCrew/releases/download/v0.8.6/SpireCrew-Player-0.8.6-win-x64.zip)

1. 完整解压到游戏目录外，双击 `start.cmd`。
2. 首次按回车登录 OpenAI，使用网关则输入 **G**。看到「等待游戏连接」后就可以进游戏了，游戏期间别关窗口。
3. 创建或加入多人房间。选角时先别点准备，按 **F7**，点「我的队友」旁的 **＋**，再点名字选角色。

## 注意事项

- 启动包已含 Node.js 和 Codex CLI，不含账号、密钥和额度。同一账号下的 AI 共用额度。
- 模型服务会收到游戏局面、可选操作、个人策略和共享聊天。AI 默认看不到队友手牌。可在 **F7 → 显示** 关闭「允许 Agent 读取我发的队伍消息」。
- 适用 Windows 游戏 v0.115.0。全队请使用同一构建（0.8.6 · d6dd9295）。每日挑战不能加 AI，超过四人仍在测试。

## 相关链接

[手动版 Mod](https://github.com/Kyuuon/SpireCrew/releases/download/v0.8.6/SpireCrew-0.8.6.zip) · [使用手册](GUIDE.md) · [网关设置](GUIDE.md#使用第三方网关) · [0.8.6 游戏端源码](https://github.com/Kyuuon/SpireCrew/tree/v0.8.6) · [一键包源码](https://github.com/Kyuuon/SpireCrew/tree/player-0.8.6)

GitHub 的 `main` 分支保留了 [0.9.0 历史代码](https://github.com/Kyuuon/SpireCrew/releases/tag/v0.9.0)。
