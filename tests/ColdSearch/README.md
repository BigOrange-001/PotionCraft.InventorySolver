# 独立寻路测试

在求解器仓库根目录用 PowerShell 运行。需要 .NET 9、Python、自己的 Steam 游戏目录和空的输出目录。地图、原始表格和跑批输出只留本地。

```powershell
$game = (Resolve-Path ..).Path
$lab = Join-Path $env:TEMP 'PotionCraft-SearchLab'
python -m venv "$lab/env"
$py = "$lab/env/Scripts/python.exe"
& $py -m pip install UnityPy==1.25.4 TypeTreeGeneratorAPI==0.0.10
& $py tests/ColdSearch/extract.py $game "$lab/maps"
dotnet build tests/ColdSearch -c Release -o "$lab/worker"
dotnet build tests/RouteAudit -c Release -o "$lab/check"
& $py tests/ColdSearch/run.py "$lab/worker" "$lab/maps" "$lab/full" --seconds 270 --segmented --workers 20 --memory 4096
& $py tests/ColdSearch/run.py "$lab/worker" "$lab/maps" "$lab/early" --stock early --only Water/Necromancy --seconds 270 --segmented
& $py tests/ColdSearch/run.py "$lab/worker" "$lab/maps" "$lab/start" --stock start --only Water/Necromancy --seconds 270 --segmented
```

每题起一个新进程，传入地图、目标和预算。引擎不接路线库。分段只在题内续算，`--segmented` 用游戏的分段预算。默认求 III 级，`--mode CountFirst` 优先件数。每题分别记录搜索耗时和整个进程耗时。搜索不得超过设定预算，含加载和初筛的进程总时间不得超过 300 秒，超时单列。示例为加载和初筛预留 30 秒。独立复核事后运行，不参与搜索。

- 分段搜索默认启用提前停止。加 `--fixed-budget` 关闭这项判断，方便比较同等预算下的结果。首解和最终候选分别做扰动回放，首解记录在 `firstPlan`，提前停止原因见 `slices[].reason`。
- `full` 提供原版 58 种材料、日盐和月盐，每种 10 万份。
- `early` 和 `start` 分别用 15 种和 4 种开局库存，不给盐。数量见 `WorldData.cs`。
- 每条路线从头模拟。单味研磨扰动为一个浮点间隔及 ±0.00001。联合研磨扰动为 ±0.0001，动作距离为 ±0.0005。变帧率和冷却顺序也参与漩涡测试。额外保留一个冷锅移动刻的强伤害余量。回放不自动校正最后一次加水。
- 搅拌用 30、60、90、120、144、165 帧和三种起始相位复核。分别模拟多次物理更新后统一结算伤害，以及每帧输入一次、物理更新逐次消耗搅拌量。后者在骨墙和沼泽边缘减速，在沼泽交界处再缩小一次搅拌量。还测 200、240、300、360 帧下物理更新之间的多次输入。随机相位、研磨、距离和加热也会一起扰动。
- 通过表示这些模拟样本全部成功，实机输入、帧序和碰撞仍需在游戏中验证。预算内没有解不能证明无解。

## 查看势能图

生成水、油、酒三张 SVG，只读取地图和物理参数。控制台报告网格规模、漩涡数量和生成耗时。求解器在内存里生成同一套数据，无需加载这些图。

    dotnet "$lab/worker/ColdSearch.dll" --atlas "$lab/maps" "$lab/atlas"

底色表示朝原点回拉至风险区前的距离。黄色表示估计可以反复加热和回拉的区域。橙色表示单向或受限区域。菱形为传送出口，出口方向单独计算。图上的连接只用于提出候选，实际移动仍需回放。

## 扩展盐实验

单独提取生命盐和虚无盐的价格及每粒效果。只在隔离程序启用，游戏快照默认不提供这两种动作。生命盐可在长路径途中恢复生命值。虚无盐仅测试完整擦除一段普通余路，不处理晶体或部分擦除。贤者之盐不参与移动。原有 `full` 组继续只用日盐、月盐，`score.py` 不接收扩展组，避免混算。

```powershell
& $py tests/ColdSearch/extract_aux.py $game "$lab/maps" "$lab/auxiliary"
& $py tests/ColdSearch/run.py "$lab/worker" "$lab/auxiliary" "$lab/extended" --seconds 30 --stock extended --segmented --only Wine/Luck Water/Necromancy
```

## 无盐件数

用 58 味原料从零搜索无盐 III 级方案，统计通过复核的最低单瓶件数。这里没有批量折扣。

```powershell
& $py tests/ColdSearch/run.py "$lab/worker" "$lab/maps" "$lab/nosalt" --stock nosalt --mode CountFirst --seconds 30 --segmented
& $py tests/ColdSearch/nosalt.py "$lab/nosalt" "$lab/nosalt.md"
```

## 搜完再对照

另一个程序可按同一规则复核新旧版本，重算价格。下例每条增加到 256 组联合扰动。它不调用搜索。直接对原始输出运行 `score.py` 也可以。

```powershell
dotnet "$lab/check/RouteAudit.dll" "$lab/maps" "$lab/full" "$lab/audited" 256
& $py tests/ColdSearch/score.py "$lab/audited" "$lab/maps" "$lab/dump.csv"
& $py tests/ColdSearch/report.py "$lab/audited" "$lab/report"
& $py tests/ColdSearch/review.py "$lab/audited" "$lab/screened"
& $py tests/ColdSearch/scarcity.py "$lab/limited.md" "$lab/early" "$lab/start"
```

将 [The Alchemist's Tome 的 Recipe Dump](https://docs.google.com/spreadsheets/d/1NnccFzDo-gujhCQ3KH7p7-2bpqcTf7hiwmb-QsPuhYI/edit#gid=595197043) 导出为 `dump.csv`。仅计同基底、同药效、同等级、价格能核对且盐种受支持的记录。参考表不传给求解器。输出保留表格摘要、行号、缺项和过滤原因。

游戏价按库存单价含盐计算。社区价按材料价四倍另加日盐每粒 0.18、月盐每粒 0.23。件数只计材料，另报盐粒数。最低价和最少件数各自比较，`one_plan` 要求同一条路线同时达标。无对照不计胜负。

`review.py` 另报独立扰动复核和当前求解器筛选都通过的结果。两者使用不同的误差组合，保留各自的失败情况。
