# Potion Craft Inventory Solver

《药剂工艺》的配方求解器。根据背包和当前锅里的状态规划路线，支持手动跟做和自动炼药。

## 功能

- 选择药效或采用顾客订单。支持水、油、酒和多效配方。
- 空锅求单个三级药效时，优先从[单强效库](src/PotionCraft.InventorySolver.Core/RouteLibrary/Strong)取解。水 41 项、油 21 项、酒 21 项都已覆盖。通过当前条件复核后直接返回，可点「继续」重新搜索。
- 空锅求多效配方时，自动尝试求解器自己算出的路线。选「优先省钱」并指定多个药效时，还能从不同配方中截取合用的部分，重新求解中间的连接。
- 装有 More Ingredients（香药与奇果）时，背包里的 40 种新增材料也能参与求解。无需额外设置。
- 比较路线的用料、成本和步骤。默认不用矿物，勾选设置里的「允许使用矿物（晶体）」后可用晶体传送。
- 默认优先不用彩虹盖，必要时尝试无盐备选。勾选「允许盐腌彩虹盖」和「允许旋转盐」后，可连续加盐调整行进方向。
- 默认允许漩涡，只选安全路线。取消勾选「只选安全路线」后，也会考虑生命余量很低或操作稍有偏差就可能失败的路线。
- 默认使用几何搜索。需要旧算法时，在设置里勾选「同时启用原版 Hybrid A*」。
- 首个方案通过游戏复核后就能执行，也可以继续等更省的方案。
- 设置里可调面板透明度（0–80%）。
- 拖动滑条设置求解时间和搜索状态的估算内存预算。单次最多 5 分钟，分段搜索共用这段时间。
- 开启提前停止后，内圈简单目标会更快结束。外圈复杂路线会多搜一会儿，达到成本下界仍会立即停。点「继续」可接着搜。

## 求解原则

每次从当前锅和库存出发。[自算路线库](src/PotionCraft.InventorySolver.Core/RouteLibrary)含 83 个单强效目标的配方、127 组多效目标的 325 张配方和 6,439 条长距离位移组合。单强效全材料方案和禁用矿物、彩虹盖的备选都要重新核对库存、当前价格、订单和安全要求。缺料或不符合设置时自动回到普通搜索。

只需要五效路线中的两个药效时，可以跳过无关收效，在收齐所需药效后结束。拼接不同路线时要重新计算衔接处的朝向、剩余路径、材料和用盐。多效候选继续与新搜出的方案竞争。中途接手已有操作的锅时，直接从当前状态搜索。长距离位移组合只提供投料和研磨建议，必须从实际位置模拟每一步。

同一次运行中，求解器还能记住当前地图上自己算出的完整多效方案。插件不会读取玩家的配方存档、回放目录或社区路线来求解，也不会自动上传结果。

地图载入时计算加水方向、回拉范围和漩涡入口分区。求解时结合当前位置、朝向、材料曲线和剩余路径评估免费移动。势能图只影响搜索顺序和候选生成，能否执行仍由物理回放和安全设置决定。

## 安装和使用

适用 Windows x64、Potion Craft 2.0.2.0。先安装 [BepInEx 5 Mono x64](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.2)。退出游戏，把安装包里的 `BepInEx` 文件夹合并到游戏目录。

在炼金室按 **Insert** 收起或展开面板。清空研钵，等锅冷却，选好目标后点「一键求解」。完整和精简面板右上角都能求解、取消和执行。超时可点「继续」。

点「自动执行」才会消耗材料。收起面板后仍能启动、看进度和停止。拖动地图和普通点击不打断执行。手动接管炼药、按 **F10** 或 **Esc** 会停止后续操作。已触发的传送仍会完成。收效后自行装瓶。

在「设置 → 自动倍速」里可调自动加盐、倒基底和漩涡移动的速度（0.5～3 倍，默认 1 倍）。仅当某步在回放中掉血到 1% 或更低时，时间线才标红。这些步骤以原速执行，优先锁定回放通过且余血最多的帧率，完成或停止后自动恢复。

切换窗口后继续自动炼药。长距离加水会先加速再减速。收效或离开漩涡后默认快速冷却，可在设置中关闭。漩涡落点偏了会按实际位置重算后续步骤，原用料能达到目标等级就继续。

自己选的药效不符合当前订单时，取消勾选「遵守顾客限制」即可求解。

自动议价和本地诊断日志默认开启，可在 `BepInEx/config/dev.potioncraft.inventorysolver.cfg` 关闭 `AutoHaggle` 和 `LogSnapshots`。

在 `[Panel]` 下改 `ToggleKey` 可更换面板快捷键，设为 `None` 可关闭快捷键。旧配置中的 F8 会自动改成 Insert，避免触发游戏读档。

同一文件的 `[Search]` 下，`Workers = 0` 自动使用约 80% 的逻辑处理器。正数指定并行上限，最多 32。游戏掉帧时可以调低。

`[Solver]` 下的 `GapPercent` 默认 0。设为 1 到 5 时，允许在距成本下界相应百分比内提前停止。

## 花园快捷操作

在花园、池塘、洞穴和地下水域，屏幕上方有独立的三个按钮。一次点击处理四个已解锁区域中的所有适用种植点，结果会在按钮下方短暂显示。无需打开求解器。教程、建造模式、切换房间和菜单中暂停使用。

- **快捷收获** 按游戏规则收取所有成熟作物，保留种子、金币、天赋及经验结算。
- **快捷施肥** 草药和蘑菇用三级纯疯长，晶体用三级纯石化。先给四片花园里能立即增产的作物用药，再用剩余药水催生已种下的种子和幼苗。每处每天最多一瓶，最多推进三个生长阶段。仍需对应天赋和种植区，不消耗低级或多效药水。结果分别显示增产和催生数量。
- **快捷浇水** 一次浇满所有缺水的种植点，跳过免浇水、已浇满和待收获的作物。

施肥和浇水都跳过动画。想让成熟作物本次增产，可以先施肥，再收获和浇水。

勾选工具栏右侧的 **超级大花园**，现有作物和新种植预览的种植碰撞半径缩至原来的 1/3，圆形占地面积约为原来的 1/9。植物保持原来的显示大小，密植时贴图可能重叠。默认关闭，选择保存在插件配置的 `[Garden]` 下，跨存档生效。取消勾选会恢复原种植半径并保留位置。需要重新布局时可先开启再移栽。

## 从源码构建

安装 .NET 9 SDK。将 `Local.props.example` 复制为 `Local.props`，填入游戏和 BepInEx 路径。

```powershell
dotnet build src/PotionCraft.InventorySolver/PotionCraft.InventorySolver.csproj -c Release -p:DeployToGame=false
dotnet run --project tests/AutoBrewChecks -c Release
dotnet run --project tests/GeometryChecks -c Release
dotnet run --project tests/NativePathChecks -c Release
```

离线 `CompoundSearch` 默认从零搜索。传入 `--library` 可使用游戏内同一套复用逻辑。已有本地地图快照时，运行 `dotnet run --project tests/CompoundSearch -c Release -- "<地图快照目录>" --check-library` 可检查内置配方、跨路线拼接、长距离位移和库存限制。

## 原作与许可

BigOrange 分支基于 [Augustus-novem 的配方手札](https://github.com/Augustus-novem/PotionCraft.InventorySolver)。

Developed with generative AI assistance, including code and documentation. Unofficial fan project by Augustus-novem. Original project materials are distributed under [MITNC-1.0 (MIT + NO CLAUDE)](LICENSE). Game assets, the game itself and third-party dependencies are excluded and retain their respective rights.
