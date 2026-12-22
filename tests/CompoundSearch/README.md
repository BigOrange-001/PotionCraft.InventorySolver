# 多效配方独立测试

先按[独立寻路测试](../ColdSearch/README.md)生成本机地图文件。在仓库根目录运行下列命令，每次运行都会从空锅开始。

```powershell
dotnet build tests/CompoundSearch -c Release -o "$lab/compound"
dotnet "$lab/compound/CompoundSearch.dll" "$lab/maps" 12 16 512 paired Dexterity:2 MagicalVision:3
```

依次指定地图目录、搜索秒数、工作线程上限、联合扰动样本数、库存和各药效等级。使用水基底，优先省钱。默认案例为灵巧 II 和透视 III，`paired` 对应现场的 16 种材料、无盐和顾客接受的四种药效。库存见 [WorldData.cs](../ColdSearch/WorldData.cs)。

程序不加载路线库或历史结果。每个分段都记录耗时、实际峰值工作线程和候选。首解时间是首次出现 `FirstGoalSeconds` 的分段起始时刻加上该值。搜索结束后对前三条候选做独立回放，扰动复核不计入搜索预算。

- `reset` 表示首选在前两次收效之间有没有加水回到原点。只加少量水调整位置不会计为回原点。
- `plans` 为空代表未找到候选。`overrun` 表示超过本题搜索预算。
- `plans[0].robust` 表示首选通过模拟扰动检查。回放逐次核对药效等级、库存和危险区。实际游戏执行仍需另测。
