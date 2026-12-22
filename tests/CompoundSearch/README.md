# 多效配方独立测试

先按[独立寻路测试](../ColdSearch/README.md)生成本机地图文件。在仓库根目录运行下列命令，每次运行都会从空锅开始。

```powershell
dotnet build tests/CompoundSearch -c Release -o "$lab/compound"
dotnet "$lab/compound/CompoundSearch.dll" "$lab/maps" 12 16 512 paired Dexterity:2 MagicalVision:3
```

依次指定地图目录、搜索秒数、工作线程上限、联合扰动样本数、库存和各药效等级。默认使用水基底，可加 `--map=Wine` 或 `--map=Oil`，优先省钱。默认案例为灵巧 II 和透视 III，`paired` 对应现场的 16 种材料、无盐和顾客接受的四种药效。库存见 [WorldData.cs](../ColdSearch/WorldData.cs)。

程序不加载路线库或历史结果。每个分段都记录耗时、实际峰值工作线程和候选。首解时间是首次出现 `FirstGoalSeconds` 的分段起始时刻加上该值。搜索结束后对前三条候选做独立回放，扰动复核不计入搜索预算。

- `reset` 表示首选在前两次收效之间有没有加水回到原点。只加少量水调整位置不会计为回原点。
- `plans` 为空代表未找到候选。`overrun` 表示超过本题搜索预算。
- `plans[0].robust` 表示首选通过模拟扰动检查。回放逐次核对药效等级、库存和危险区。实际游戏执行仍需另测。

## 三道外圈题

按[视频分 P](https://www.bilibili.com/video/BV1B24y1e7jd/)的目标在本机水基底独立求解。下列命令只指定药效和等级，收效顺序由搜索器决定。

```powershell
dotnet "$lab/compound/CompoundSearch.dll" "$lab/maps" 300 6 32 full --fixed-budget --map=Water Charm:1 Curse:1 Explosion:1 Inspiration:1 Levitation:1
dotnet "$lab/compound/CompoundSearch.dll" "$lab/maps" 300 6 32 full --fixed-budget --map=Water Curse:1 Fear:1 Invisibility:1 Levitation:1 Necromancy:1
dotnet "$lab/compound/CompoundSearch.dll" "$lab/maps" 300 6 32 full --fixed-budget --map=Water Rejuvenation:3 Luck:2
```

依次对应 P83、P88、P70。每段的 `RebuildTrials` 和 `RebuildWins` 表示尝试重建的次数和通过复核的降价次数。`RefitWins` 包含 `StitchWins`，后者统计保留中间材料、同时调整两端研磨的成功次数。各段的改进可能被后续路线替换。

## 贤者之盐最低价挑战

用本机原版配方。每瓶在所有包含所需药效的基底上分别从零搜索，取通过复核的最低价。游戏里仍用当前锅的基底。日盐、月盐按库存标准价计费，不计批量折扣、天赋返还、设备及配方购买费。

先按 [独立测试](../ColdSearch/README.md) 准备游戏目录、地图、Python 环境和 RouteAudit。在仓库根目录运行，输出目录需要是新的。

```powershell
dotnet build tests/CompoundSearch -c Release -o "$lab/tour" -p:DeployToGame=false
& $py tests/CompoundSearch/challenge.py $game "$lab/maps" "$lab/tour" "$lab/chain" --stage all --seconds 20 --workers 16
& $py tests/CompoundSearch/score.py --all "$lab/best" "$lab/chain"
dotnet "$lab/check/RouteAudit.dll" "$lab/maps" "$lab/best" "$lab/recheck" 128
```

- 去掉两处 `all` 选项（`--stage all` 和 `--all`）可只算最后一批药剂。
- 每瓶每个基底独立计时，默认禁用路线库和停滞早停。用 `--only PhilosophersSalt-12-Water` 单跑一题。任务编号、容器名和输入哈希在 `manifest.json`。
- `score.py` 可接受多批输出，逐瓶选最低价。跨批汇总不代表单次表现。缺瓶不报总价。整条生产链按本机配方的基础产量折算，每粒成本列在 `score.json`。
- 复核目录的 `robust` 和 `screen` 都要看。复核不向搜索器回传路线。

只比较多效搜索时，生成题目用 `--stage compound`，汇总用 `--compound`。保留原容器编号，跳过单效瓶，不折算每粒价格。两版使用相同地图、库存、时间和线程设置，分别输出到新目录。

`score.json` 的 `actions` 和 `crystals` 统计逐瓶择优后的实际操作和晶体用量。单题分段里的 `OrdinaryTours` 是纯普通材料搜索次数，`FreeMoves` 是新搜索模拟通过的中途回拉和漩涡转向次数，两者均包含最后没有入选的候选。
