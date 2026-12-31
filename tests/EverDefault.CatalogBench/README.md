# 规则目录重建基准

这个独立的 net48 控制台项目测量一次 `RuleCatalog.Rebuild`。所有规则都由内存中的合成数据生成，均已启用，模式为 `Manual`，动作为 `LogOnly`。程序不启动服务、不执行规则，也不读取本机的规则文件、注册表或文件关联。

## 复测两个版本

在 Windows 上使用同一套 .NET SDK 和 .NET Framework 4.8，从包含本项目的仓库根目录运行 PowerShell。把 `..\EverDefault-baseline` 换成待比较的另一个完整源码目录。两次构建使用同一份基准源码，第二次指定生产代码所在目录。每次构建成功后再运行程序。

~~~powershell
$project = '.\tests\EverDefault.CatalogBench\EverDefault.CatalogBench.csproj'
$bench = '.\tests\EverDefault.CatalogBench\bin\Release\net48\EverDefault.CatalogBench.exe'
$baseline = (Resolve-Path -LiteralPath '..\EverDefault-baseline').Path

dotnet build $project -c Release --no-incremental "-p:CatalogSourceRoot=$baseline"
if ($LASTEXITCODE -ne 0) { throw "基线版本构建失败" }
& $bench
if ($LASTEXITCODE -ne 0) { throw "基线版本验证失败" }

dotnet build $project -c Release --no-incremental
if ($LASTEXITCODE -ne 0) { throw "当前版本构建失败" }
& $bench
if ($LASTEXITCODE -ne 0) { throw "当前版本验证失败" }
~~~

输出开头包含 Core 和 Service 模块的 MVID，以及进程位数。比较前核对加载的程序集和位数，避免将重复运行的同一构建当作两个版本。以 `#` 开头的说明行之后是 CSV。

新版构建后可单独执行 `& $bench --large`。该模式分别生成 10,000 条共享同一个键的自定义规则和 10,000 条共享一个扩展名的默认应用规则，每组有 49,995,000 对冲突。仅验证总数、所有 ID 和末尾 128 对，不生成完整文字列表。程序先检查计数属性，并用 490 条规则试跑，单次重建线程分配超过 2 MiB 时停止。请勿用旧实现强行运行大规模基准。

## 固定输入和校验

每组有 490 条规则，前四组都使用同一值名 `Theme`。

| 场景 | 输入分布 | 冲突对 | 涉及规则数 |
| --- | --- | ---: | ---: |
| custom-distinct | 同一键，490 种期望值 | 119805 | 490 |
| custom-same | 同一键，全部同值 | 0 | 0 |
| custom-repeated | 同一键，7 种期望值交错排列，每种 70 条 | 102900 | 490 |
| custom-separate-keys | 490 个不同键，各自不同的期望值 | 0 | 0 |
| app-distinct | 单一合成扩展名，490 个不同 ProgId | 119805 | 490 |

每轮检查目录是否发布了返回的快照、规则数量、冲突总数、冲突 ID 集合及每条规则的 `IsConflicting` 结果。明细检查从末尾倒序独立推导最多 128 对，按顺序比对双方 ID 并检查描述非空。通过反射读取 `_reports` 和可用的 `ConflictCount`，避免公共属性 `ConflictReports` 深拷贝全部明细。若内部表示改变，需要同步调整这段独立校验。

## 读数口径

每组先预热一轮，再测五轮，每轮使用新目录与同一批输入。各指标独立取中位数。预热和实测均执行相同校验。

- `median_rebuild_ms` 仅计重建调用的墙钟时间。输入构造、显式 GC、校验及按需读取冲突明细都在计时区间外。
- `median_thread_allocated_bytes` 为当前线程在重建区间内的累计托管分配增量，包含调用期间已经回收的临时对象。
- `median_retained_delta_bytes` 估计快照仍被引用时的托管堆增量。在重建前后各执行两次完整 GC，中间等待终结器，再读取 `GC.GetTotalMemory(false)`。输入与目录全程保活，结果快照保活至校验结束。这个差值受运行时缓存、堆计量和回收噪音影响，可能为负。最小值与最大值有助于判断波动。它不能代表进程峰值或单个对象的精确大小。
