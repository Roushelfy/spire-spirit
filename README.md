# 塔灵（Spire Spirit）

[English](README.en.md)

《杀戮尖塔 2》的 AI 模组。右上角开一个小面板，写着这一步它会怎么打，也可以让它从头到尾替你打完一局。模型是在恐惧模式里练的，先放出来的是铁甲战士，标准模式 A10 也能打。

| 铁甲战士 | SpireNet v2.2（原模型） | 塔灵 |
|---|---|---|
| 恐惧模式 | 37.7% | **72.9%** |
| 标准模式 A10 | 93.7% | **97.2%** |

两个模型打同一批种子，每项各 10,000 局，游戏版本 v0.115.0，不 SL，不搜索，不看随机种子。AI 只用画面上看得到的信息，不知道抽牌堆的顺序。

这里是模组的源代码，现成的模组在 [Releases](https://github.com/Roushelfy/spire-spirit/releases/latest)。它改自 lithegreat 的 [sts2-ai](https://github.com/lithegreat/sts2-ai) v0.3.5。第一次提交是原样导入的上游代码，后面的提交是我们改的，想看改了哪里，直接对比就行。

## 安装

只想玩的话不用编译，下载现成的就行：

1. 在 Steam 里右键游戏 → 属性 → 游戏版本及测试版，选 `public-beta`，等它更新完。模组需要 v0.115.0 或更新，恐惧模式目前也只在这个分支上。
2. 到 [Releases](https://github.com/Roushelfy/spire-spirit/releases/latest) 下载 `SpireSpirit` 开头的 zip，约 39 MB。战士的模型已经在里面，不用另外下载。旁边的 `Source code` 是源代码，不用下。
3. 解压，把 `Sts2SpireSpirit` 文件夹整个放进游戏的 `mods` 文件夹，没有就新建一个。在 Steam 里右键游戏 → 管理 → 浏览本地文件，就能打开游戏所在的位置：
   - Windows、Linux：`mods` 和游戏程序 `SlayTheSpire2` 放在同一个文件夹里。
   - Mac：右键 `SlayTheSpire2.app` → 显示包内容，`mods` 放在 `Contents/MacOS` 里。
4. 启动游戏。第一次装模组时会问“是否要加载模组？”，点“加载模组”，游戏会自己关掉，再打开一次就行。
5. 用铁甲战士开一局，面板在右上角。

一开始是“建议”模式，只推荐，不替你点。F7 走一步，F8 换模式，F9 换战斗速度（战斗外停多久在设置里调），F10 收起或展开面板。SpireAdvisor 和 sts2-ai 也用这几个键，同时装了的话，在游戏的“模组设置”里只开一个。

开着模组时，游戏用的是另外复制的一份存档，原来的存档不动。更新时先删掉旧的 `Sts2SpireSpirit` 文件夹，再放新的。不想用了，删掉这个文件夹就行。

目前在 Mac 上测过。Windows 和 Linux 上遇到问题，请提 [Issue](https://github.com/Roushelfy/spire-spirit/issues)。

## 和上游的区别

- 换上了在恐惧模式里接着练的战士模型（从 SpireNet v2.2 开始）。读局面的代码、词表和选项屏蔽规则都跟着训练时的版本走。
- 面板重写了，在 `src/Sts2Rl.PlayerMod/DreadHud.cs`：一个胜率、三种模式、这一步的几个选项。收起来以后，顶栏留一个胜率按钮，点一下展开。
- 全自动时，只等一次点击的窗口它会自己关掉，比如教程、潘多拉魔盒变出来的牌、先古之民的对话。你自己打开的牌组、地图和暂停菜单它不碰。
- 多人模式用的也是单人模型：只看你自己的角色，队友和多人专属卡牌不算在内。
- 设置里可以打开“全自动时自动开下一局”，走菜单的做法来自 spire-advisor。
- 去掉了联机模型和其他角色。

## 自己构建

要先装 .NET 9 SDK 和 Python 3，还要有一份游戏（v0.115.0）。

```bash
git clone --recursive https://github.com/Roushelfy/spire-spirit.git
cd spire-spirit
mkdir -p runtime/game/data_sts2_windows_x86_64 runtime/publicized
```

从游戏目录里把 `sts2.dll`、`GodotSharp.dll`、`0Harmony.dll` 复制到 `runtime/game/data_sts2_windows_x86_64`。Windows 在 `data_sts2_windows_x86_64` 文件夹，Mac 在 `SlayTheSpire2.app/Contents/Resources/data_sts2_macos_arm64`，不管哪个系统，都放进上面那个文件夹。然后：

```bash
dotnet run --project third_party/sts2-ai-core/tools/Publicizer -- runtime/game/data_sts2_windows_x86_64/sts2.dll runtime/publicized/sts2.dll
dotnet run --project tests/Sts2Rl.Tests -c Release
python3 scripts/package.py --model IRONCLAD.snm --out 输出文件夹
```

最后一条会编译模组，按创意工坊的规则检查一遍，再把成品放进 `输出文件夹/content`，不会上传任何东西。把 `content` 整个复制到游戏的 `mods/Sts2SpireSpirit` 就能用。

`IRONCLAD.snm` 是模型文件，不在仓库里，在 [Releases](https://github.com/Roushelfy/spire-spirit/releases/latest) 那个 zip 的 `models` 文件夹里。想换成自己练的权重，用 `python/sts2_export/export_spirenet.py` 导出，它需要 [SpireNet](https://github.com/YuuLuo/spirenet) 的 Python 代码。

## 感谢

- [SpireNet](https://github.com/YuuLuo/spirenet) 和 [spire-advisor](https://github.com/YuuLuo/spire-advisor)，作者 YuuLuo（雨落丶星尘），MIT 许可。模型从 SpireNet v2.2 接着练，读局面的代码和面板样式来自 spire-advisor。
- [sts2-ai](https://github.com/lithegreat/sts2-ai) 和 [sts2-ai-core](https://github.com/lithegreat/sts2-ai-core)，Copyright (C) 2026 Hengsheng Li（lithegreat），GPL-3.0-or-later。模组的其余部分都建立在它上面。

## 许可

[GPL-3.0-or-later](LICENSE)，和上游相同。里面来自 SpireNet 和 spire-advisor 的部分仍是 MIT，全文见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。游戏里的文字和数据归 Mega Crit 所有。
