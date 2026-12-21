# 配方手札 · Potion Craft Inventory Solver

**0.7.0 beta 1 · Windows x64 · 简体中文界面 / Chinese UI**

给《药剂工艺：炼金模拟器》玩家的配方规划助手。它根据你背包里现有的材料、当前锅的位置与余路规划配方。你可以手动选药效，也可以点「采用顾客」读取订单。

**[下载玩家安装包](https://github.com/Augustus-novem/PotionCraft.InventorySolver/releases/download/v0.7.0-beta.1/PotionCraft.InventorySolver-0.7.0-beta.1.zip)** · [报告问题](https://github.com/Augustus-novem/PotionCraft.InventorySolver/issues)

## 安装

1. 适配目标为 Potion Craft 2.0.2.0，Windows 64 位。先安装 [BepInEx 5 Mono x64](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.2)，启动一次游戏后退出。
2. 从 Releases 下载带版本号的插件 ZIP。把其中的 `BepInEx` 文件夹合并进含有 `Potion Craft.exe` 的游戏目录。升级时退出游戏，覆盖同名文件，避免保留重复 DLL。
3. 进入炼金室，按 **F8** 收起或恢复面板。打开完整视图，选择目标后点「一键求解」。

```text
Potion Craft/
└─ BepInEx/
   ├─ plugins/PotionCraft.InventorySolver/
   │  ├─ PotionCraft.InventorySolver.dll
   │  └─ PotionCraft.InventorySolver.Core.dll
   └─ config/PotionCraft.InventorySolver.routes
```

路线库可选，推荐安装。没有它仍可搜索，但复杂配方可能更慢或找不到方案。卸载时退出游戏，删除上面列出的插件目录和路线文件。保留其他 Mod 和 BepInEx 本身。

## 怎么用

- **多效配方**　选药效与等级，点「+ 多效」加入目标，点列表项删除。总计最多五级，可配 III + II 或五种 I 级。按步骤逐次拉风箱，冷却后再继续。
- **顾客订单**　「遵守顾客限制」会检查必选条件及勾选的加分条件。缺少某种加分材料时，可取消该项再求解。需要额外药效时会尝试挑选兼容副效。
- **选择路线**　支持水、油、酒，最多可比较四套方案。可切换成本或材料件数优先。遇到难题可点「继续」扩大搜索。
- **执行配方**　依次研磨、投入、搅拌和倒基底，留意药瓶生命与原版显示的等级。「磨到位」默认关闭，开启后需手动触发。插件不会自动执行整锅配方。

## 测试版注意事项

提示的研磨量、停点和回程是一条预计可行的操作路径。其他操作也可能成功。搜索有时间上限，无法保证找到最低成本或最高等级，超时也不代表库存不足。实际路径有偏差时请以原版药瓶为准，停手冷却后重新求解。建议先用常见材料试用。

首次加载后可在 `BepInEx/config/dev.potioncraft.inventorysolver.cfg` 修改设置。

| 设置 | 默认值 | 功能 |
| --- | --- | --- |
| Panel / ToggleKey | F8 | 收起或恢复手札 |
| Trading / AutoHaggle | true | 玩家开始议价后，自动点击话题及成交格 |
| Trading / AutoHaggleAutoStart | false | 自动开始议价 |
| Advanced / EnableExactGrindAssist | false | 启用手动触发的研磨辅助 |
| Diagnostics / LogSnapshots | true | 将顾客、库存变化与药瓶采样写入本机 BepInEx 日志 |

反馈请附游戏版本、基底、目标与等级、预期和实际结果。分享日志前请移除无关个人信息。

## English

This unofficial Chinese-language mod plans recipes from your inventory and current cauldron state. Pick a customer order or combine effects up to five tiers. Compare up to four plans and follow the steps manually. Suggested stops are estimates. Check the in-game tier and health before collecting each effect.

For Potion Craft 2.0.2.0 on Windows x64, install BepInEx 5 Mono x64 first. Close the game and merge the ZIP's **BepInEx** folder into the game directory. Press **F8** in the alchemy room. Auto-haggling after manual start and local diagnostic logging are enabled by default. Set **AutoHaggle** or **LogSnapshots** to false to disable them.

## Development and license

Build with .NET SDK 8. Copy `Local.props.example` to `Local.props`, set the paths to your own game and BepInEx installation, then run `dotnet build src/PotionCraft.InventorySolver/PotionCraft.InventorySolver.csproj -c Release`. The repository contains plugin source. The optional precomputed route catalog comes with the player ZIP.

Developed with generative AI assistance, including code and documentation. Unofficial fan project by Augustus-novem. Original project materials are distributed under [MITNC-1.0 (MIT + NO CLAUDE)](LICENSE). Game assets, the game itself and third-party dependencies are excluded and retain their respective rights.
