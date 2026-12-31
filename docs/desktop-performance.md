# Windows 桌面性能复测

## 复测方法

在装有 .NET Framework 4.8 和项目所需 .NET SDK 的 Windows 上，从仓库根目录执行下面两条命令。第一条验证控件行为，第二条运行基准。

```powershell
dotnet run --project tests/EverDefault.DesktopSmoke -c Release
dotnet run --project tests/EverDefault.DesktopSmoke -c Release -- --measure
```

对照版本为 `c71fcfa`。在独立目录展开该提交，将本次的 `tests/EverDefault.DesktopSmoke/Program.cs` 和 `Measurements.cs` 复制到对照目录的同一路径，运行第二条命令。两版共用同一份输入和断言。测试只加载 WPF 资源，使用内存数据和模拟宿主，不显示窗口，不启动服务，不应用规则。

每项预热一次，再取 5 轮的中位数。每轮先回收垃圾，计时区间内不主动触发回收。分配量来自 `GC.GetAllocatedBytesForCurrentThread`，只计当前线程新分配的托管字节，无法代表进程峰值内存。没有用固定耗时判定测试通过，机器负载、运行库和磁盘都会影响耗时。

## 一次同机对照

| 操作 | 预期结果 | 原版耗时 | 改动后耗时 | 原版分配 | 改动后分配 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1,600 条同值名、不同固定路径，4 种期望值 | 0 条冲突 | 215.95 ms | 0.63 ms | 131.90 MiB | 0.39 MiB |
| 320 条共享 4 个扩展名和 2 个协议，选择一致 | 0 条冲突 | 288.74 ms | 0.44 ms | 144.82 MiB | 0.19 MiB |
| 同上，首条规则的扩展名选择不同 | 319 条冲突 | 315.21 ms | 1.62 ms | 144.59 MiB | 0.92 MiB |
| 5,000 个保护项，重复应用未变化的快照 | 5,000 项 | 2.65 ms | <0.01 ms | 3.15 MiB | 0 B |
| 5,000 条规则，连续 5 次搜索并布局 | 累计 6,344 行 | 128.99 ms | 50.16 ms | 23.24 MiB | 2.90 MiB |

- 冲突检查只覆盖 `RuleConflictDetector.Detect`。有通配符的路径仍使用原匹配逻辑。若大量规则确实互相冲突，输出所有冲突对本身就需要二次方量级的工作。
- 保护页每轮连续调用 25 次 `ApplySnapshot`，报告单次平均值的中位数。不含首次建立索引、网络、IPC 或实际服务轮询。可通过测试检查暂停到期、时钟回拨和筛选后的计数。
- 搜索依次输入 `Demo 1`、`Demo 15`、`Demo 150`、`Demo 15`、空串，每次在 850 × 640 的内存控件上测量并布局。结果包含搜索和控件布局，不含屏幕合成。以上数据只适用于表内负载。

## 回归检查

```powershell
dotnet test tests/EverDefault.Tests -c Release --filter "FullyQualifiedName~RuleConflictDetectorTests|FullyQualifiedName~DesktopListPerformanceTests|FullyQualifiedName~DesktopSearchPerformanceTests|FullyQualifiedName~EditorFlowBackup"
```

备份测试在临时目录往返 10,000 条禁用规则，并检查旧版 v1 文档、16 MiB 字节上限和后段校验失败时保留原文件。实际发送给服务的请求仍受既有 IPC 帧上限约束。文件能读回不保证任意大小的批次都能一次提交。
