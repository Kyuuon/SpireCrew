# 尖塔队友 · Spire Crew

《杀戮尖塔 2》联机 Mod。一个人开房能带三个 AI，和朋友联机也能一人带一个。AI 自己出牌、喝药、拿奖励、逛商店，选路时也有它一票。

全队都要装 Mod，只有带 AI 的人需要下载启动包。包里有 Node.js 和 Codex CLI。**请自备能用 Codex 的 OpenAI 账号和额度**，也可以[接自己的网关](GUIDE.md#使用第三方网关)。

[订阅 Steam 工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3863522536) · [下载 AI 队友一键启动包（Windows x64）](https://github.com/Kyuuon/SpireCrew/releases/download/v0.8.6/SpireCrew-Player-0.8.6-win-x64.zip) · [使用手册](GUIDE.md)

![四人战斗中按住 F8 展开手牌，左下角是队聊](preview/expand.png)

按住 **F8** 看手牌和费用。你有痛击，小鹿有打击，就按 **Enter** 跟她说一句 `@小鹿 等我先给右边挂易伤`。

## 加 AI 队友

1. 把启动包完整解压到游戏目录外，双击 **`start.cmd`**。
2. 首次按回车，在浏览器里登录。已经配好网关就输入 **G**。看到「等待游戏连接」就可以进游戏了。每台电脑开一个窗口，玩的时候别关。
3. 创建或加入多人房间。选角时先别点准备，按 **F7** 或点聊天框的齿轮，在「我的队友」旁点 **＋**。点新队友的名字选角色。

![右上角「我的队友」已加到三人](preview/team.png)

选了储君，就可以在「个人策略」里写 **「这把硬玩铸剑」**，按回车保存。他选牌、逛商店、出牌时都会参考这句话。下局同一个位置还会沿用，换角色时记得改。

![储君的个人策略写着「这把硬玩铸剑，优先拿铸剑牌」](preview/agent.png)

## 战斗和选路

- **暂停**　聊天里发 `@1 /wait` 暂停 1 号，`@1 /go` 继续。普通喊话只是建议，已经打出的牌照常结算。
- **接管**　按 F7 点队友名字，选「接管」，打完点「交还」。之后用 **Ctrl + F6** 就能来回切换。
- **看状态**　血条旁带金色菱形的是协作增益，鼠标移上去看说明。[看实机图](preview/buffs.png)
- **投票**　地图上能看到每个人投了哪条路。标点能提醒 AI，但不算投票。想让 AI 跟票，在「跟随真人」里点亮「路线」。公共事件和宝箱遗物可以分开设。

![三位队友都投了第 3 列的战斗，房主还没投](preview/votes.png)

截图来自测试房间，`mock` 是模拟玩家。对白和部分状态是预设的。[战斗队聊](preview/dialogue.png) · [气泡和弹幕](preview/effects.png) · [十二人队伍](preview/twelve.png)

## 用量和隐私

同一账号下的 AI 共用额度。局面、可选操作、个人策略和共享聊天会发给模型服务。队友手牌默认不发。在 **F7 → 显示** 关闭「允许 Agent 读取我发的队伍消息」，你的发言就只有真人能看见。

适用 Windows 游戏 v0.115.0，Mod 0.8.6（d6dd9295）。每日挑战不能加 AI，超过四人仍在测试。[手动安装和常见问题](GUIDE.md#安装和常见问题)

GitHub 的 `main` 保留了 [0.9.0 历史代码](https://github.com/Kyuuon/SpireCrew/releases/tag/v0.9.0)。[0.8.6 游戏端源码](https://github.com/Kyuuon/SpireCrew/tree/v0.8.6) · [一键包源码](https://github.com/Kyuuon/SpireCrew/tree/player-0.8.6)。
