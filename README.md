# 配方手札 · Potion Craft Inventory Solver

**BigOrange 自动炼药试用版 0.7.2-bigorange.2 · 基于 Augustus-novem 的 0.7.0 beta 1 · Windows x64**

给《药剂工艺：炼金模拟器》玩家的配方规划助手。它根据你背包里现有的材料、当前锅的位置与余路规划配方。你可以手动选药效，也可以点「采用顾客」读取订单。

[原作者的 0.7.0 beta 1 安装包](https://github.com/Augustus-novem/PotionCraft.InventorySolver/releases/download/v0.7.0-beta.1/PotionCraft.InventorySolver-0.7.0-beta.1.zip) 可用于回退。自动炼药功能由本地分支添加。

## 自动炼药试用

1. 已经安装原版手札的玩家先退出游戏，再把试用包中的 `BepInEx` 合并到游戏目录，替换插件目录中的两个同名 DLL。原有设置、路线库和其他模组可以保留。要回退，退出游戏后用原作者包里的两个 DLL 覆盖。
2. 在非教程的炼金室清空研钵、放下手中物品，等锅冷却。选择药效和等级，点「一键求解」，有多个方案时先选好要观察的那条。核对预计等级、材料件数和用盐量，点击「自动炼药」才会开始消耗库存。保底路线按面板预计的等级执行。也可以先手动做一段，再以当前锅重新求解。
3. 极简面板显示步骤、用料件数和当前动作，点「完整」可查看全部步骤。自动炼药会调用研磨辅助，无需更改手动研磨设置。收完最后一个药效后请自行检查、保存配方或装瓶。
4. 点「停止」、按 **F10** 或 **Esc** 可停止。折叠面板、切换窗口、离开炼金室、点击面板外的游戏区域也会停止。已消耗的材料不会返还，已投出的材料和已开始的移动可能继续。检查研钵和锅，接手或在稳定后重新求解。

晶体可以投料后立即传送，也可以先排进锅里，等路线指定的步骤再触发。锅里已有晶体时可直接重新求解。自动执行会在晶体入口轻搅，等游戏完成传送，核对落点、剩余晶体数量和后续路径再继续。按停止键会取消后续操作，已触发的传送仍由游戏完成。

开始前会检查起点和库存。执行中核对用料与停点，收效前核对实际药效和等级。漩涡、半程搅拌和倒基底仍可能受帧率、碰撞与原版取样误差影响。自动炼药会真实消耗材料，建议先用常见材料。此版本仅通过编译与离线逻辑检查，尚未完成游戏内实测。

在 `BepInEx/LogOutput.log` 中搜索 `[AutoBrew]` 可查看各步材料、研磨目标、实际停点、余路、生命值、已收药效和停止原因。日志可能在下次启动后被覆盖。

## 安装

1. 适配目标为 Potion Craft 2.0.2.0，Windows 64 位。先安装 [BepInEx 5 Mono x64](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.2)，启动一次游戏后退出。
2. 首次安装可先从上面的原作者包取得路线库，再把试用包内的 `BepInEx` 文件夹合并进含有 `Potion Craft.exe` 的游戏目录。升级时退出游戏，覆盖同名文件，避免保留重复 DLL。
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

- **多效配方**　选药效与等级，点「+ 多效」加入目标，点列表项删除。总计最多五级，可配 III + II 或五种 I 级。续做时，自动炼药按各个剩余药效的目标等级收效。例如锅里已有治疗 III，接下来要做疯长 II，就会在疯长 II 级时拉风箱。
- **顾客订单**　「遵守顾客限制」会检查必选条件及勾选的加分条件。缺少某种加分材料时，可取消该项再求解。需要额外药效时会尝试挑选兼容副效。
- **选择路线**　支持水、油、酒，最多可比较四套方案。可切换成本或材料件数优先。遇到难题可点「继续」扩大搜索。
- **手动配药**　依次研磨、投入、搅拌和倒基底，留意药瓶生命与原版显示的等级。「磨到位」按钮默认关闭，开启后需手动触发。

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

This unofficial Chinese-language mod plans recipes from your inventory and current cauldron state. Pick a customer order or combine effects up to five tiers. Compare up to four plans. This local BigOrange build adds an experimental “自动炼药” button to execute the selected plan using real inventory, including immediate and queued crystal teleports. Press F10 to stop further actions. A teleport already in progress will finish. Spent materials stay spent. Check the result before bottling manually.

For Potion Craft 2.0.2.0 on Windows x64, install BepInEx 5 Mono x64 first. Close the game and merge the ZIP's **BepInEx** folder into the game directory. Press **F8** in the alchemy room. Auto-haggling after manual start and local diagnostic logging are enabled by default. Set **AutoHaggle** or **LogSnapshots** to false to disable them.

## Development and license

Copy `Local.props.example` to `Local.props`, set the paths to your own game and BepInEx installation, then run `dotnet build src/PotionCraft.InventorySolver/PotionCraft.InventorySolver.csproj -c Release -p:DeployToGame=false`. Run the offline checks with .NET SDK 9 using `dotnet run --project tests/AutoBrewChecks -c Release`. The optional precomputed route catalog comes with the upstream player ZIP.

Developed with generative AI assistance, including code and documentation. Unofficial fan project by Augustus-novem. Original project materials are distributed under [MITNC-1.0 (MIT + NO CLAUDE)](LICENSE). Game assets, the game itself and third-party dependencies are excluded and retain their respective rights.
