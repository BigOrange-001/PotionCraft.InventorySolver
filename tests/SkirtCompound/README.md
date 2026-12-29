# 制盐机器题与定量幻影裙复合药剂

## 从本机提取题目

在仓库根目录运行。准备已安装 UnityPy 的 Python、.NET 9 SDK，以及按 ColdSearch 格式导出的四份本地地图数据。下面用 PowerShell，游戏目录默认为仓库上一级。把地图和输出根目录改成自己的位置。

```powershell
$game = (Resolve-Path ..).Path
$maps = Join-Path $HOME 'PotionCraft-SearchLab\maps'
$out = Join-Path $HOME 'PotionCraft-SearchLab\my-skirt-run'
New-Item -ItemType Directory -Path $out -Force | Out-Null
python tests/CompoundSearch/salt_machine.py "$game" "$maps" "$out\manifest.json" |
    Tee-Object -FilePath "$out\machine.txt"
```

脚本只从安装包读取炼金机的 `LegendaryRecipe` 定义，按产盐量找到各类盐，递归追踪炉内前置物。每个药剂槽用效果出现次数还原等级，再与各基底的可用药效取交集。不会启动游戏、读取存档、读取玩家配方或连接社区网站。地图、游戏包和本机生成的清单留在仓库之外。

- `chains` 给出每种盐从第一阶段到成品的依赖顺序。共用的前置阶段只在 `stages` 中保存一次。
- `stages` 给出各阶段的炉料、药剂槽名称、药效等级和盐产量。炉料不算药剂题。
- `cases` 将每个槽展开到所有可用基底。编号沿用安装包中的槽位顺序，完整键如 `MoonSalt-02-Wine`。同一槽在不同基底的路线须独立搜索。
- `maps` 与 `packHash` 用来识别输入版本。若地图更新，应重新生成清单。

本次本机版本共提取 5 种盐、5 个前置阶段、94 个药剂槽。61 个单效槽均要求三级，按基底展开有 124 例，可按基底与药效关联单效搜索结果。33 个复合槽按基底展开有 52 例，水 33、油 10、酒 9。虚无之盐第 1 槽与贤者之石第 2 槽的水基底要求相同，一次搜索可服务两个槽位。输出按槽分别保留，两者的 `reference` 相同。

## 离线搜索

```powershell
dotnet build tests/SkirtCompound -c Release -p:DeployToGame=false --artifacts-path "$out\build"
$dll = (Get-ChildItem "$out\build\bin\SkirtCompound" -Recurse -Filter CompoundSearch.dll |
    Select-Object -First 1).FullName
$env:SKIRT_ALLOW_RISK = '0'
dotnet "$dll" "$maps" "$out\manifest.json" "$out\safe-run" 4 5 '1,2'
$env:SKIRT_ALLOW_RISK = '1'
dotnet "$dll" "$maps" "$out\manifest.json" "$out\risk-run" 4 5 '1,2'
```

最后三个必填参数依次是每题搜索时限秒数、并行题数和要求的幻影裙份数列表。每个任务使用一个求解工作线程。搜索计时不含载入地图和结束后的独立复核。每个输出目录按份数分层，同名结果会被覆盖。追加重试应使用新的目录。需要单独尝试某题时，在参数尾部给出完整键。

```powershell
dotnet "$dll" "$maps" "$out\manifest.json" "$out\extra" 8 1 '3,4' PhilosophersSalt-03-Wine
```

该工具只处理复合槽。每题从空锅开始，库存只有指定份数的幻影裙和各十万粒日、月盐。允许加水、搅拌、漩涡传送、沿漩涡转至中途标记和中途收效。每份幻影裙必须实际搅拌。默认直接调用复合求解器，不载入路线库。盐耗等于该瓶投放的日盐粒数加月盐粒数。产量、炉料及其他前置药剂的消耗不参与这一瓶的计分。

## 复核与汇总

```powershell
$env:SKIRT_ALLOW_RISK = '0'
dotnet "$dll" "$maps" "$out\manifest.json" "$out\best" --audit 5 '1,2,3,4' "$out\safe-run" "$out\risk-run" "$out\extra"
$env:SKIRT_ALLOW_RISK = '1'
dotnet "$dll" "$maps" "$out\manifest.json" "$out\nominal" --audit 5 '1,2,3,4' "$out\safe-run" "$out\risk-run" "$out\extra"
Remove-Item Env:\SKIRT_ALLOW_RISK
python tests/SkirtCompound/summarize.py "$out" best nominal
```

每瓶从空锅完整重放，检查材料、库存、日月盐、收取的药效及等级。常规搜索结束后独立压力测试使用 32 组联合扰动，复核时增加到 64 组，另有单项研磨、搅拌与加水距离、帧率及漩涡等检查。两种模式都保留压力测试结果。

| 输出 | 如何读取 |
| --- | --- |
| `nominal` | 按原操作完整重放成功的最低已找到盐耗。若 `robust=false`，某些扰动下可能失败。 |
| `best` | 另通过求解器的安全余量、帧率和扰动筛选，以及独立压力复核的最低已找到盐耗。 |
| `<目录>/<份数>/<题目>.json` | `salt` 为通过该模式的最低粒数，`null` 表示本次没有合格结果。复核文件的 `plans[0].steps` 为完整配方，`source` 记录来源批次，`runs` 记录参与比较的批次。 |
| `<目录名>.json` | 按阶段和槽位索引通过的配方，分别列出日、月盐用量、步骤数、最低血量、回原点步骤和配方文件路径。 |
| `<目录名>.csv` | 每行一个槽位与基底。数字为日月盐合计，短横线表示有尝试但未通过，空白表示没有对应批次。可选的 `before` 目录用于列出 1、2 份的基线对照。 |

逐题复核文件的 `nominalMinimum` 为原操作的最低血量，`plans[0].minHealth` 为原操作和各次成功扰动重放中的最低血量。失败扰动单列在 `plans[0].errors` 中，首次失败时的位置偏差见 `plans[0].firstFailure`。汇总索引里的 `health` 对应 `plans[0].minHealth`。仅看最低血量无法判定是否稳健。

比较时固定基底、药效等级、幻影裙份数和验收标准。对多个批次择优时保留各自预算，单次限时结果与多轮择优结果分开报告。限时未命中不能证明无解，最低已找到的盐耗也不保证全局最优。离线重放不等同于在游戏里实际酿制。

## 独立冷算和增量筛选

冷算使用默认环境，`SKIRT_USE_ROUTES`、`SKIRT_HINT` 和 `SKIRT_MEND` 均不设置，`SKIRT_ALLOW_RISK` 设为 0。用冻结版本与新版本分别编译，在同一清单上运行 `4 5 '1,2'`，输出到 `before` 和 `after`。运行 `python tests/SkirtCompound/compare_cold.py "$out"` 可生成 `cold-comparison.csv`，保留双方未命中、变贵和掉解记录。每瓶压力检查在计时外执行，使用相同的 32 组联合扰动。

以下选项用于另外的候选生成批次，不能混入冷算成绩。

- `SKIRT_USE_ROUTES=1` 允许从已编译的自算库开始优化，仍须按当前请求完整复核。
- `SKIRT_HINT` 可设为一次搜索或复核的输出目录，只跑其中有已解配方的题。求解器会按当前请求完整回放，并尝试联合调整各段的盐量、搅拌距离、研磨量和倒液量。换成稳健模式后，若原配方仅在无扰动下成功，还会测试逐步加盐换取余量。计时包括候选回放及搜索内部的全部验证。
- 将 `--audit` 换成 `--align` 时，用最后的日月盐把三级目标对准中心角，重新检查游标移动及压力余量，安全模式下使用。它会改变配方。
- 安全模式下将 `SKIRT_MEND` 设为上一轮名义结果目录，再运行普通搜索命令。工具依据失败动作附近的转向和搅拌距离生成变体，保留通过独立压力检查的候选。用完清除该变量，再将变体目录与其他原始结果一起交给 `--audit`。

把待比较的旧版 TSV 所在目录和旧版整库回放 JSON 所在目录分别设为 `$library`、`$verified`。运行以下命令核对两者的复合药效、份数、盐耗与安全标签，再导出严格新增或降盐的配方。输出应取未用过的新目录。

```powershell
python tests/SkirtCompound/refine.py "$out" "$library" "$verified" best nominal delta
```

`delta/best` 对比旧版稳健结果，`delta/nominal` 对比旧版全部原操作成功结果。两者可能重合，重复槽位也各自保留。汇总路线时按基底、整组药效和幻影裙份数去重。对照表中的 `before` 为空代表该档原先没有合格结果。

## 五种不同药效的长配方

已有同份数完整配方时，可用逐轮压盐和局部修复。输入沿用上面离线搜索的目录格式，每个 `份数/题目.json` 取第一条原操作成功的配方。每轮用独立输出目录，命令中的秒数是每题的搜索时间，不含最终重放。下例只处理已有输入的题目。

```powershell
$env:SKIRT_ALLOW_RISK = '0'
$env:SKIRT_FIVE = "$out\best"
$env:SKIRT_ROUND = '1'
dotnet "$dll" "$maps" "$out\manifest.json" "$out\five-1" 4 5 '2,3,4,5,6,7,8,9,10,11'
Remove-Item Env:SKIRT_FIVE
$env:SKIRT_REPAIR = "$out\nominal"
$env:SKIRT_ROUND = '3'
dotnet "$dll" "$maps" "$out\manifest.json" "$out\repair" 90 2 '4,7' PhilosophersSalt-01-Wine PhilosophersSalt-12-Water
Remove-Item Env:SKIRT_REPAIR, Env:SKIRT_ROUND
dotnet "$dll" "$maps" "$out\manifest.json" "$out\screened" --audit 5 '2,3,4,5,6,7,8,9,10,11' "$out\best" "$out\five-1" "$out\repair"
```

- `SKIRT_FIVE` 保留材料份数与收效顺序，同时减少相反方向的两次用盐，并可将相邻搅拌的停点前移或后移。整圈换向仅在日月盐转角恰好对称且整圈可用整数粒表示时尝试。倒液、触发伤害与漩涡时机会改变结果，每次改动都要重新执行。可用 `SKIRT_STRICT_EDITS=1` 为每次接受的修改增加完整扰动筛查，耗时相应提高。
- `SKIRT_REPAIR` 只在稳健模式使用。它记录最早出现的危险接触或收效临界点，固定已经过关的前段，在附近调整盐量、搅拌距离和倒液量。中间的 `.partial` 与 `.trace` 是诊断记录，不能作为通过的配方。
- `SKIRT_ROUND` 改变伪随机顺序和修复余量。多轮时，将上轮审计后的目录作为下一轮输入。每一轮保留原始基线，以免一个修改失败后丢失旧配方。
- 独立审计会按完整成品盐耗从低到高复测。同一次 `--audit` 可同时包含不同轮次的候选。稳健模式要求通过求解器的漂移测试和两种各 64 组的组合扰动。名义模式只要求原操作完整执行成功。有限扰动无法涵盖实际操作的所有误差。

## 路程与盐量下界

以下命令在同一套地图上另算下界，并用原库和新旧回放检查是否错误排除了已知可行解。份数列表应覆盖全部待复核的旧库与新结果。此步骤无需启动游戏。

```powershell
dotnet "$dll" "$maps" "$out\manifest.json" "$out\floor" --floor 3 '1,2,3,4,5,6,7,8,9,10,11'
python tests/SkirtCompound/check_floor.py "$out" "$verified" floor before after best nominal
```

`floor-comparison.csv` 逐题列出转角、几何、合并下界、至少需要的弧长、可用弧长和各批次的盐耗差额。弧长栏为 0 时，表示该题未计算多段弧长证书。复合弧长计算限于空锅、指定收效组合、最多六份、可确认轨迹与漩涡运动规则的情况。超出范围时，仍保留可用的角度与通用几何下界。

1. 按实际药效功率曲线，分别放宽位置和方向，求各等级允许的最大偏角及半径。将加水回正视为免费。若未转到基底的对面，正向和反向偏角必须分别付盐。枚举最大正偏角，剩余目标由反向覆盖。达到对面本身也至少要付出半圈转角。这一估计允许任意收效次序。
2. 将每份幻影裙按原有顺序拼成一条弧长轴，允许提前截断，允许后续倒液抹掉位移。每段需要从一个范围走到另一个范围。前一点可以先向基底任意收缩，再取距离下界。漩涡一经接触就允许免费移到入口圆内任一点或出口。大收效圈再用较小的圆覆盖，避免同一次收效从一头进入却从另一头出发。
3. 对给定盐量，未满半圈的总转角限制了每一份余路能转到的方向区间。将每个方向上可能产生的最大正向位移按弧长累加。每个弧长小格都取其中最有利的切线，逆向损失允许完全抹掉。沿弧长轴找到能满足每段投影要求的最早位置。对每组已收药效做最短路传播，覆盖不同收效顺序、漩涡链及部分旋转。二分寻找首次通过这些必要条件的整数盐量。
4. 同一撮盐能同时转动瓶身与余路，所以合并下界取各项最大值。若忽略碰撞并允许任意旋转，仍然需要比全部幻影裙更多的总弧长，才标记 `InsufficientArc`。下界的独立计算耗时只供分析，实际冷算内部也包含下界耗时。

`after` 中的 `budgets` 记录开场尝试过的整数盐量上限，包含端点。从下界开始逐级提高，随后以当前已验证的最低盐耗为上限继续扩大搜索。每档只搜索有限的候选，没命中不能据此提高理论下界。只有完整重放成功且盐耗等于有效下界，才证明这份固定基底、份数与目标组合已经达到最低盐耗。若其扰动复核未通过，仍应把稳健路线单列。
