# EverDefault 2.x 桌面端改进与验收

第一轮以 `5f3069c` 为对照，后续检查基于合并后的 `c71fcfa`。文末保留第一轮的 100 项清单。表中给出自动化测试名或建议的手动检查步骤。手动步骤供维护者复核，未全部执行。

## 新旧版本对照

在独立测试目录中，用相同的模拟 IPC 响应驱动两个版本的轮询和通知逻辑。未启动生产服务或写入系统关联。

| 场景 | 2.1.0 对照版 | 本次修改 |
| --- | --- | --- |
| 首次历史为空，接着收到第一条可通知活动 | 0 条通知 | 1 条通知 |
| 同批有较早的成功记录和较新的失败记录 | 提示成功 | 优先提示失败 |
| 新后台沿用原版本号，首次读取规则失败，随后恢复 | 继续显示旧规则 | 重试并显示新规则 |
| 已有编号 1，增量只返回 2 和 4，完整页包含 3 | 显示 4、2、1 | 补读后显示 4、3、2、1 |

## 在 Windows 上复核

使用支持 `.slnx` 的 .NET SDK 和 .NET Framework 4.8，在仓库根目录执行以下命令。脚本用 Release 构建解决方案，运行隔离用例，核对每一组都确实执行，然后加载已编译的 WPF 控件。控件检查使用内存中的模拟后台，禁用 Dispatcher 消息处理，不进入正式启动流程。

```powershell
./tests/Verify-Desktop.ps1
```

本轮在 Windows 上通过了 281 个 xUnit 用例（上一轮 227 个，本轮新增 54 个），以及 20 项离屏 WPF 控件检查（本轮新增 3 项）。

## 追加的可靠性检查

| 故障场景 | 预期行为 | 复核位置 |
| --- | --- | --- |
| 12 个客户端持有同一份旧设置，同时保存不同修改 | 新版后台只接受其中一次，其他请求返回冲突，界面保留草稿。重试先读取最新值 | `DesktopConcurrencyTests`、`DesktopSettingsWriteTests`、`TestSettings` |
| 规则重载期间查询状态、重载异常，或者在两次读取之间服务发生切换 | 版本号和规则同时发布，拒绝将不匹配的结果缓存在当前版本 | `InFlightRebuildKeepsPreviousRevisionUntilPublication`、`MismatchedRuleResponsesAreNeverCachedAsCurrent` |
| 新建规则保存成功但未收到回复，确认期间后台改动目标 | 草稿沿用原编号，重试时先核对已提交的规则。已知目标发生变化时中止覆盖 | `EditorFlowReliabilityTests` |
| 保留期清理了部分日志，最新一条编号未变 | 刷新活动列表，清除过期的导出内容，不把历史当成新通知 | `RetentionRefreshesRowsWithUnchangedLastIdWithoutReplayingAlerts`、`TestActivity` |
| 旧日志数组截断、单行损坏或超长，备份目录混入无关文件 | 恢复能读取的记录，首次重写时留存原件，跳过无关文件 | `StorageReliabilityRecoveryTests` |
| 两份配置的写入被打断、回退副本损坏或文件已被手动编辑 | 重启时恢复一致的文件对，无法判定时保留现场并停止加载 | `StorageReliabilityPairTests` |

### 两份配置如何恢复

`JsonRuleStore` 和 `JsonBaselineStore` 同时有变更时先暂存两份内容。后台写入 `rules.json.pending`，按顺序替换规则和基线文件，最后清理临时内容。恢复时只使用程序指定的文件路径和本次操作的编号，通过文件摘要核对前后内容。单文件修改仍走单文件替换。

独立进程试验使用同一套临时目录，写入进程在指定步骤退出。第二个进程只使用磁盘上的文件进行恢复。

| 写入进程退出的位置 | 恢复后的规则 | 恢复后的基线 |
| --- | --- | --- |
| 已暂存，未替换 | 旧 | 旧 |
| 只替换了规则 | 旧 | 旧 |
| 已替换两份，未清理标志 | 新 | 新 |

保留的 `.pending` 和 `.prev` 文件可能用于恢复。遇到内容不匹配时应先复制整个数据目录，核对两份配置和恢复文件。不要单独删除标志来跳过检查。两份配置均可识别时，重复执行恢复不改变结果。

### 状态查询的内存分配

在 Windows、.NET Framework 4.8 和 Release 下使用预先构造的 `NameSpaceRule` 列表，预热后对同一份 `RuleCatalogSnapshot` 分三轮比较 `Rules.Count` 与 `RuleCount`。以 `GC.GetAllocatedBytesForCurrentThread()` 的差值除以调用次数，取三轮中位数。此处仅测读取数量，未涵盖整次 IPC、监控或渲染。

| 规则数 | 每轮读取次数 | 原实现每次分配 | 新实现每次分配 |
| ---: | ---: | ---: | ---: |
| 6 条 | 10,000 | 1,552 B | 0 B |
| 1,000 条 | 300 | 232,680 B | 0 B |
| 10,000 条 | 40 | 约 2.42 MB | 0 B |

## 验证边界

- 没有操作真实注册表、安装或切换服务、改写系统默认应用、实际点击托盘。跨进程试验没有模拟物理断电、磁盘永久故障或独立后台同时写同一个数据目录。
- 设置冲突检测、日志清空和保留期变化的可靠识别需要界面和后台一起更新。旧版设置请求仍可提交，缺少条件校验。规则编辑时的复核依赖最新已收到的快照，无法消除所有外部并发写入。
- 日志启动回放最多保留 10,256 条及约 3,355 万个文本字符。单条超过 1,677 万字符时会跳过，损坏的旧数组只恢复首个错误前的完整部分。发生不完整回放时，重写会在同目录保留 `.recovery-*` 原件，额外占用磁盘空间。归档可能含历史活动，清空当前日志不会清理这些归档。
- 现有的自定义 `IBaselineStore` 可以继续使用。需要撤销批次时可实现可选的 `ICancelableBaselineStore`。双文件启动恢复只适用于内置 JSON 存储。

## 后台状态、活动通知与退出

| 编号 | 改进 | 代码位置 | 自动化用例或复核步骤 |
| ---: | --- | --- | --- |
| 1 | 首次成功读取空历史时建立通知起点，保留第一条新通知，首次读取失败不回放历史 | NotificationCenter.Process | `EmptyBaselineDoesNotSwallowFirstAlert`、`MissingInitialReadDoesNotReplayHistory` |
| 2 | 单次遍历选出本批最新的可提醒失败，静音期间的事件不在恢复时补发 | NotificationCenter.Process | `NewestFailureWinsRegardlessOfWireOrder`、`MutedEventsAreConsumed` |
| 3 | 分别限制全局和单规则通知频率，回拨系统时钟或重启后台时重置冷却 | NotificationCenter.Reset、Process | `CooldownsHaveIndependentBoundaries`、`TimeRollbackDoesNotBlockFutureNotifications` |
| 4 | 后台重启后强制刷新规则，首次读取失败时即使版本号相同也继续重试 | StatusPollingService.Fetch | `SameRevisionAfterRestartRetriesFailedRules` |
| 5 | 校验增量日志的顺序、缺口和末尾编号，不连续时重新获取最新一页 | StatusPollingService.Contiguous | `DiscontinuousDeltasFetchNewestPage` |
| 6 | 日志突增一整页时直接读取最新 500 条，正常追加只复制保留行并复用旧对象 | StatusPollingService.LoadLog | `LargeBurstUsesOneLatestPage`、`PartialPageEvictsOnlyOldestRows` |
| 7 | 同会话读取失败保留已知历史和游标，换会话后禁止展示前一次的日志 | StatusPollingService.Fetch | `BrokenResponsePreservesLastGoodPageAndCursor`、`FailedFullReadOnNewSessionDoesNotLeakOldLogs` |
| 8 | 清空日志后更新清空计数，即使新记录复用相同编号也能替换旧内容 | EngineHost.ClearLog、ServiceStatus.LogGeneration | `ClearFollowedByReusedIdInvalidatesOldContents` |
| 9 | 轮询期间合并重复刷新，保留最后一次手动刷新或写入后的重读请求 | MainWindow.Refresh | 在模拟后台延迟响应期间连续按 F5，确认随后仅追加一轮读取 |
| 10 | 每个页面首次切回时接收独立的服务重启标志，后台设置读取失败可重试 | MainWindow.ApplyToCurrentPage、LoadAndApplySettings | `PageRestartMarkerIsIndependentOfPollResult`，另模拟首次读取设置失败 |
| 11 | 托盘连接前不显示正在保护，关闭保护时禁用定时暂停，避免意外开启 | TrayIconHost.SetState、ProtectionCommands.PauseForAsync | `PauseDoesNotEnableDisabledMonitoring` |
| 12 | 明确区分取消、隐藏和退出，退出等待设置保存，保存失败时再次确认 | CloseBehaviorDialog、TrayIconHost.Exit、MainWindow.ConfirmExitAsync | 运行 WPF 检查中的 `TestClosePrompt` 和 `TestSettings`，另模拟保存失败后取消退出 |

## 页面和设置

| 编号 | 改进 | 代码位置 | 自动化用例或复核步骤 |
| ---: | --- | --- | --- |
| 13 | 活动记录新增「仅记录」筛选，可单独找出未拦截且未失败的事件 | Pages/ActivityPage.xaml.cs 的 SetFilter、DesktopPageTools.Matches | `TermsCanSpanRuleTimeAndDetails`，另用三种结果切换筛选 |
| 14 | 活动搜索支持跨字段、多关键词、本地时间和规则编号 | DesktopPageTools.cs 的 Terms、Matches、DesktopPageTools.cs 的 Matches | `TermsCanSpanRuleTimeAndDetails` |
| 15 | 按实际 UTC 分钟与独立字段分组，避免相对时间或竖线拼接产生错误合并 | DesktopPageTools.cs 的 GroupRows | `GroupsUseActualMinutesAndResetCounts`，`DistinctFieldsAndOutcomesCannotCollapse` |
| 16 | 列出已加载、匹配和合并后的数量并向辅助技术播报 | Pages/ActivityPage.xaml.cs 的 ApplyFilter 与 ResultCount | 筛选两条相同活动，核对匹配两条且显示一组 |
| 17 | 新活动待查看期间，重复的刷新不再丢失提示或打断阅读 | Pages/ActivityPage.xaml.cs 的 ApplySnapshot | 下滚后追加一条活动，再返回相同编号的新列表，检查阅读位置和待查看提示 |
| 18 | 离线时继续允许搜索和导出缓存，保留断线提示并禁止清空 | Pages/ActivityPage.xaml.cs 的 ApplySnapshot | 断开模拟后台后搜索缓存，再核对导出和清空按钮 |
| 19 | 修复滚动后详情展开状态串到其他记录的问题 | Pages/ActivityPage.xaml 的 Expander.IsExpanded | 展开一条记录并滚动至远处，再滚回确认只有对应记录展开 |
| 20 | 搜索框按 Esc 清除查询，切换筛选或修改关键词后回到结果顶部 | Pages/ActivityPage.xaml.cs 的 OnSearchKey、SetFilter、OnSearchChanged | 滚到末尾再输入、按 Esc、切换筛选，分别检查首行 |
| 21 | 活动长标题换行，保留数量和时间列，悬停可核对 UTC 时间 | Pages/ActivityPage.xaml 的 CountChip 所在 DockPanel、Pages/ActivityPage.xaml 的 Time 与 Utc 绑定 | 使用长路径标题和多条重复记录缩小窗口，核对计数徽章，对照一条已知时间的活动与导出的 UTC 时间 |
| 22 | 后台导出筛选命中的原始活动，写完临时文件后发布且拒绝覆盖已有文件 | Pages/ActivityPage.xaml.cs 的 OnExport、DesktopPageTools.Export、DesktopPageTools.cs 的 Export | `ExportPreservesEveryEntryAndRefusesToReplaceFiles` |
| 23 | CSV 保留中文、引号、逗号和换行，将疑似公式的外部文本按字面值输出 | DesktopPageTools.cs 的 CsvCell、Export | `ExportPreservesEveryEntryAndRefusesToReplaceFiles`，`CsvFormulaIsLiteral` |
| 24 | 清空前说明会删除隐藏和未加载的记录，两个入口均防重复提交并处理通信失败 | Pages/ActivityPage.xaml.cs 的 OnClear、Pages/SettingsPage.xaml.cs 的 OnClearLog | 模拟延迟与异常，核对每个入口同一时间只提交一次并可恢复操作 |
| 25 | 服务切换时清除旧活动与规则映射，旧规则失效时编辑入口给出明确反馈 | Pages/ActivityPage.xaml.cs 的 ApplySnapshot、OnAdjust | 返回 `NewSession` 且日志为空，再对已移除的规则尝试编辑 |
| 26 | 命令先按匹配质量排序再限量展示，同时给出总命中数和截断提示 | DesktopPageTools.cs 的 FindCommands、Controls/CommandPalette.xaml.cs 的 ApplyFilter、DesktopPageTools.FindCommands | `ExactCommandCanWinBeyondSixtyAndTiesRemainStable` |
| 27 | 命令面板支持跨标题和说明的多词搜索 | DesktopPageTools.cs 的 FindCommands | `CommandSearchCombinesFields` |
| 28 | 命令搜索框支持 PageUp 和 PageDown 跳选，并在首尾停止 | Controls/CommandPalette.xaml.cs 的 OnQueryKeyDown | 连续翻页到首尾并回车执行选中项 |
| 29 | 关闭命令面板时恢复焦点，释放候选命令与回调，取消过期的延迟聚焦 | Controls/CommandPalette.xaml.cs 的 Open、Close、Controls/CommandPalette.xaml.cs 的 Close 及 ResultList | 从输入框快速打开并关闭面板，确认可直接继续打字，关闭后检查 `ItemsSource` 和候选列表，重复打开观察容器回收 |
| 30 | 首页区分同步失败、空规则和全部停用，只统计启用项，同步失败时隐藏启动操作 | Pages/HomePage.xaml.cs 的 ApplySnapshot | 分别发送 Rules 为 null、空列表和非空列表的运行中快照，返回 `RulesUnavailable` 且 `ServiceRunning` 为 false，核对首页和推荐项均提示同步中 |
| 31 | 跨日暂停显示恢复日期，主页和活动页复用列表时定期更新相对时间 | Pages/HomePage.xaml.cs 的 ApplySnapshot | 用次日恢复的快照核对本地日期和时间，原地更新 TimeText 后复用列表，再发送无日志的新会话快照 |
| 32 | 首页最近活动可通过 Tab 选择，用 Enter 或空格打开，有逐项朗读的标题 | Pages/HomePage.xaml 的 RowRoot、HomePage.xaml.cs 的 OnRecentItemKey | 只使用键盘从最近活动进入记录 |
| 33 | 读取成功前锁定后台字段，忽略过期或跨服务会话的读取结果 | Pages/SettingsPage.xaml.cs 的 SetFormReady、LoadAsync、Pages/SettingsPage.xaml.cs 的 ApplySnapshot | 延迟读取并返回空载荷，确认后台字段保持禁用，先发起旧读取，随后切到新会话或修改表单，再返回旧请求 |
| 34 | 设置页接入未保存离开检查，断线保留草稿，重连可直接重试 | Pages/SettingsPage.xaml.cs 的 HasUnsavedChanges、ApplySnapshot、OnSaveNow | 改动后断开模拟后台并尝试切页，重连后立即保存 |
| 35 | 串行保存并等待后续改动，避免旧回复覆盖新主题或丢掉新的自动保存 | Pages/SettingsPage.xaml.cs 的 SaveNowAsync、SaveAsync、Pages/SettingsPage.xaml.cs 的 SaveOnceAsync | 延迟首次保存，继续修改后按 Ctrl+S，核对最后保存的值，连续切换主题，分别模拟第一次保存成功和失败 |
| 36 | 重新载入确认期间暂停延迟自动保存，取消放弃时恢复计时 | Pages/SettingsPage.xaml.cs 的 OnReload | 编辑后立即重新载入，在确认框等待一秒，再分别取消和确认 |
| 37 | 阻止保留期限下溢和无效枚举选项，显示可操作的错误提示 | DesktopPageTools.cs 的 TryRetention、Pages/SettingsPage.xaml.cs 的 ValidateRetention、Pages/SettingsPage.xaml.cs 的 SaveOnceAsync | `InvalidRetentionIsRejected`、`RetentionMustFitUtcCutoff`，模拟无法识别的枚举值，点击保存并检查无请求发出 |
| 38 | 单独设置失败通知，通知和更新子选项随总开关联动并保留原值 | Pages/SettingsPage.xaml.cs 的 UpdateDependencies、ApplyToUi、SaveOnceAsync | 关闭和重开通知，修改失败提醒，核对保存后重新读取的 `NotifyOnFailure`，选定频率，关闭检查再打开，确认原值仍在 |
| 39 | 服务安装状态复查移到后台并忽略过期结果，状态未知时锁定模式操作 | Pages/SettingsPage.xaml.cs 的 RefreshModeSectionAsync、UpdateModeButtons | 模拟两次状态检查倒序返回，核对按钮跟随最新结果 |
| 40 | 关于页断线时清理旧版本信息，移除排除整个程序与数据目录的建议 | Pages/AboutPage.xaml.cs 的 ApplySnapshot、ClientVersion、Pages/AboutPage.xaml 的杀毒软件提示 | 依次传入完整和断线快照，断线后只保留界面版本，查看关于页，核对不再建议排除程序和数据目录 |
| 41 | 只合并本次编辑字段，保留其他入口已修改的设置、暂停期限和授权名单 | SettingsPage.MergeEdits | `ThemeEditPreservesWizardTrayAndServiceChanges`、`FollowUpEditUsesSubmittedFormInsteadOfUnseenServerChanges` |
| 42 | 全局执行前读取最新界面快照，确认后再核对连接、规则和会话，变化时停止提交 | HomePage.CanRunNow、MainWindow.BuildPaletteCommands | `ManualRunRechecksRulesAndSessionAfterConfirmation` |
| 43 | 暂停、恢复和开关使用独立副本，保存失败时不污染已显示的规则 | ProtectionCommands、ProtectionPage.OnToggle | `PauseAndResumeAreDetachedFromPublishedRules` |

## 规则编辑、备份与向导

| 编号 | 改进 | 代码位置 | 自动化用例或复核步骤 |
| ---: | --- | --- | --- |
| 44 | 切换标签时忽略子控件事件，发现无效高级配置时原地提示并保留输入 | RuleEditorWindow.OnTabChanged | 编辑名称后切换模式，名称与草稿保持不变，定时填写 0 后点基础配置，仍留在高级页并显示错误 |
| 45 | 往返基础与高级配置时保留命名、禁用状态和定时设置，移除已删除的目标 | Services/RuleDraft.cs.KeepAdvancedOptions、Controls/BasicConfigView.LoadRule | `BasicTargetEditPreservesAdvancedOptionsAndNewSelection`，高级配置删除一项后返回基础页，剩余勾选与草稿一致 |
| 46 | 拒绝把已有规则或带高级选项的草稿拆成多条默认启用的规则 | RuleDraft.BasicSaveError、RuleEditorWindow.OnSave | `SplittingAdvancedDraftCannotSilentlyApplyEnabledDefaults` |
| 47 | 保存与更换应用不再意外解除规则的临时暂停 | Pages/RuleEditorPanel.BuildRule、Pages/RuleModulePage.ChangeAppAsync、RuleEditorWindow.OnSave | 使用有暂停截止时间的示例规则，检查编辑后对象的 `PausedUntilUtc` |
| 48 | 统一嵌入式编辑和独立编辑的保存校验，避免无效轮询秒数被静默改为 60 | Pages/RuleEditorPanel.BuildRule | 在独立弹窗输入 -1 或文字作为定时秒数，保存应失败 |
| 49 | 保存自定义规则时保留匹配文本的首尾空白和已有空字符串 | Pages/RuleEditorPanel.BuildCustom | 分别载入空串和含前后空格的期望值，仅改名称后核对 `ExpectedData` |
| 50 | 清理失效的成功提示，长错误自动换行，保留按钮所需空间 | Pages/RuleEditorPanel.ClearStatus、ResetFields、ShowError、RuleEditorWindow.xaml、Pages/RuleEditorPanel.xaml | 保存后马上换行或制造错误，上一条绿色提示消失，最小窗口展示多条缺失目标的错误信息，确认按钮无遮挡 |
| 51 | 仅在内容真正变化时提示冲突，保留未保存草稿，覆盖或重建前确认 | Pages/RuleModulePage.ApplySnapshot、EditorSaveAsync、Services/RuleDraft.cs.SameContent | `SnapshotDetectsConflictsButIgnoresTimestampNoise`，取消覆盖后草稿仍在，`SnapshotDetectsConflictsButIgnoresTimestampNoise` |
| 52 | 避免快速连按保存或执行产生并发请求，异常退出后恢复按钮 | Pages/RuleModulePage.RunExclusive | 模拟延迟响应并连按 Ctrl+S，确认只收到一次请求，抛错后可重试 |
| 53 | 搜索和筛选隐藏当前行时禁用针对该行的操作，Delete 键只在列表内生效 | Pages/RuleModulePage.UpdateButtons、OnPageKeyDown | 过滤掉选中行，确认删除和执行均不可用，焦点移至表单按 Delete |
| 54 | 规则搜索覆盖自定义值名和规则 ID，可用活动记录里的 ID 定位规则 | Pages/RuleModulePage.Matches、Pages/RuleModulePage.xaml | 分别输入值名和局部 GUID 查询同一行 |
| 55 | 创建测试规则、换应用或删除前明确提示草稿损失 | Pages/RuleModulePage.TestRuleAsync、ChangeAppAsync、DeleteAsync | 编辑未保存时分别触发并取消，检查原草稿 |
| 56 | 手动执行时标明使用已保存版本，涉及删除的规则另需确认 | Pages/RuleModulePage.RunSelectedAsync | 以模拟主机打开未保存的删除规则并取消，确认未发执行请求 |
| 57 | 区分完整成功、部分完成、跳过和未启动，回报计数不齐时提示核对 | Services/RuleApply.cs.FullyApplied、DescribeResult | `ReportsIncompleteExecution`、`StartedWithMissingCountsIsNotSuccess` |
| 58 | 后台确认保存后，即使执行回复无法解析也保留保存状态，避免误重试 | Services/RuleApply.cs.SaveAndRunAsync | `InvalidExecutionReplyDoesNotUndoAcknowledgedSave`、`DecliningImmediateExecutionSendsOnlySave` |
| 59 | 导出先写同目录临时文件，回读校验通过并确认覆盖后再替换目标 | Services/RuleBackupFile.cs.Write、Services/BackupService.cs.ExportAsync | `UnreadableExportCannotReplaceUsableBackup`、`ExistingDestinationRequiresExplicitReplacementAndLeavesNoTempFiles` |
| 60 | 备份读写及批量序列化转到后台，避免重复操作交叠 | Services/BackupService.cs.RunAsync、ImportAsync、ExportAsync、Services/RuleApply.cs.SendAndReadAsync | 导入大型测试文件时再次触发导出，确认提示稍后重试且界面响应 |
| 61 | 解析前限制备份大小，并为嵌套层级设置上限 | Services/RuleBackupFile.cs.Read | `OversizeDocumentIsRejectedBeforeParsing` |
| 62 | 拒绝不支持的版本、类型元数据、多根 JSON、重复字段和大小写冲突 | Services/RuleBackupFile.cs.Read、CheckNames | `RefusesAmbiguousOrUnsupportedDocument`，`RejectsDuplicateKeysAndMultipleJsonRoots`、`RefusesAmbiguousOrUnsupportedDocument`、`BackupRejectsInvalidUtf8AfterBom` |
| 63 | 校验枚举、字段类型、系统范围、定时值和规范化后的重复扩展名，报告具体出错行 | Services/RuleBackupFile.cs.ParseRule、ValidateEnum | `FailedRowRejectsWholeBatchAndIdentifiesPosition` |
| 64 | 备份往返保留日期外观的普通文本，避免自动解析改变匹配内容 | Services/RuleBackupFile.cs.Read | `PortableBackupPreservesLiteralStringsAndCreatesFreshIdentity` |
| 65 | 导入前显示数量及影响，截短超长规则名并清理换行和方向控制字符 | Services/BackupService.cs.ImportAsync、Services/BackupService.cs.PreviewName | 用含禁用和删除动作的模拟备份，确认数量并取消，主机应未收到保存请求，`PreviewDoesNotAllowMultilineNamesOrSplitSurrogatePairs` |
| 66 | 向导提交期间防重入，无法确认规则保存结果时先提示核对列表 | FirstRunWindow、RuleApply | `FirstRunNeverRetriesAnUnconfirmedBatch`、`FirstRunSkipWaitsForSettingsAndBlocksConcurrentSave` |
| 67 | 向导单独重试失败的设置保存，部分执行时由用户决定是否只保存设置 | FirstRunWindow、RuleApply | `FirstRunSettingsRetrySendsNoRulesTwice`、`FirstRunIncompleteExecutionWaitsForExplicitSettingsOnlyAction` |

## 配置、活动存储与回退

| 编号 | 改进 | 代码位置 | 自动化用例或复核步骤 |
| ---: | --- | --- | --- |
| 68 | 设置文件被其他进程独占时保留错误，解锁后可重读原配置 | Json/JsonFile.ReadStrict | `LockedReadCanRetryWithoutCachingDefaults` |
| 69 | 隔离空文件、顶层 `null` 和多段 JSON，同秒再次损坏也不覆盖上次隔离文件 | Json/JsonFile.Read | `BrokenSettingsNeverOverwriteAnEarlierQuarantine` |
| 70 | 遇到无效 UTF-8 字节保留损坏原文，防止静默替换字符 | Json/JsonFile.ReadStrict | `InvalidUtf8IsPreservedForRecovery` |
| 71 | JSON 直接从读取器解析并写入临时文件，避免读写整份配置的中间字符串 | Json/JsonFile.ReadStrict、Write | 复核反序列化和序列化均直接使用流，执行 `Upsert_ThenReload_PreservesRuleAndType` |
| 72 | 带偏移的暂停时间和日志时间统一为 UTC，避免跨时区误判 | Json/Serializer.Create、JsonChangeLogStore.LineSettings | `OffsetDatesBecomeUtcBeforeComparisons` |
| 73 | 隔离设置草稿和可变授权名单，保存失败不改变生效配置 | JsonSettingsStore.Load、Save | `SettingsCopiesAndFailedSaveCannotMutateLiveSettings` |
| 74 | 缓存排序后的规则视图，读取时深复制嵌套集合，避免外部修改污染缓存 | JsonRuleStore.Get、GetAll、ReplaceAll、JsonRuleStore.GetAll、Save | `RuleGraphsAndSortedViewsRemainDetached` |
| 75 | 忽略历史规则数组中的空行，避免后续排序或批量更新失败 | JsonRuleStore.Load | `NullRuleRowsDoNotPoisonNextMutation` |
| 76 | 更新或删除失败后保留旧规则，后续保存不夹带失败改动 | JsonRuleStore.UpsertMany、DeleteMany | `FailedRuleChangesNeverLeakIntoNextSave` |
| 77 | 损坏的基线文件保留原状并阻止覆盖，避免把未知原值当成缺失 | JsonBaselineStore.Load | `InvalidBaselinesCannotBeReplacedAsIfAbsent` |
| 78 | 按规则编号查基线，查询结果与存储内容分离，写入后索引失效重建 | JsonBaselineStore.Copy、JsonBaselineStore.GetForRule | `DetachedBaselineRecordsAndIndexStayConsistent` |
| 79 | 先完整读取基线输入序列再动原数据，枚举中途失败时保留旧记录 | JsonBaselineStore.ReplaceForRule | `InterruptedEnumerationCannotPartiallyModifyBatch` |
| 80 | 嵌套批次仅在最外层落盘，提交失败后回退索引与记录 | JsonBaselineStore.EndBatch | `FailedBatchCommitRollsBackIndexAndRecords` |
| 81 | 修改规则前先核实基线能否读取，损坏时保持原规则文件不变 | RuleStoreBatch.Commit、JsonBaselineStore.BeginBatch | `InvalidBaselineBlocksRuleDeletionBeforeAnyWrites` |
| 82 | 基线提交失败时回退已写入的规则，采集中断时丢弃未提交的基线 | RuleStoreBatch.Commit、JsonBaselineStore.CancelBatch | `FailedSecondWriteRestoresRulesAndCanRetry`、`InterruptedBatchDiscardsPartialBaselineAndRule` |
| 83 | 活动记录按行加载并在整理时逐行写出，减少整文件字符串和行数组分配 | JsonChangeLogStore.Load、Rewrite | `CompactionPublishesNewestTenThousandInOneCommit` |
| 84 | 兼容旧数组、截断尾行及没有行尾换行符的日志，追加后可重新读取 | JsonChangeLogStore.Load、JsonChangeLogStore.AppendLine | `NextAppendSurvivesReload` |
| 85 | 带 UTF-16 标记的旧日志先转为 UTF-8 再追加，避免新旧记录混合编码 | JsonChangeLogStore.Load | `Utf16LogIsMigratedBeforeUtf8Append` |
| 86 | 顺序日志免排序，乱序历史按编号稳定排序并处理编号溢出 | JsonChangeLogStore.Load | `OutOfOrderIdsAndOverflowHaveStablePaging`、`NearOverflowLogStillAllowsRepeatedAppend` |
| 87 | 日志缓存与调用参数、事件参数和查询结果隔离，保持分页游标有效 | JsonChangeLogStore.Copy | `ReusedEntriesSubscribersAndQueriesCannotModifyHistory` |
| 88 | 清空或维护失败时保留原历史，成功清空时同步重置最后编号 | JsonChangeLogStore.Clear、Maintenance、Trim | `FailedLogMutationsDoNotPublishPhantomState` |
| 89 | 达到日志容量上限时将追加与压缩合并为一次原子替换，失败可重试 | JsonChangeLogStore.Append | `CompactionPublishesNewestTenThousandInOneCommit` |
| 90 | 验证备份编号、保留设备名、路径分隔符以及文件名与内部编号的一致性 | NameSpaceBackupStore.Save、IsValidId、NameSpaceBackupStore.ReadMatching | `InvalidBackupIdsNeverWriteFiles`，`MismatchedBackupDoesNotAppearOrShadowAnotherRecord` |
| 91 | 系统时钟回拨时仍保留刚完成的备份，同一时间的历史记录按名称决定保留顺序 | NameSpaceBackupStore.Trim | `ClockRollbackDoesNotEvictJustCreatedBackup` |
| 92 | 清理旧备份时排除无关、已损坏或被替换的文件，移除前再次核实归属 | NameSpaceBackupStore.Trim | `RetentionIgnoresUnrelatedDamagedAndMismatchedFiles`、`RetentionRechecksPreviouslyValidBackupBeforeRemoval` |

## 更新检查

| 编号 | 改进 | 代码位置 | 自动化用例或复核步骤 |
| ---: | --- | --- | --- |
| 93 | 手动、自动检查统一固定打开官方 HTTPS 发布页，忽略返回的 `html_url` | UpdateChecker.cs 的 UpdateInfo.ReleaseUrl | `UsesOnlyOfficialUrlAndComparesNumericVersions` |
| 94 | 拒绝异常标签、草稿和预发布，保留可选 v 或 V 及 2–4 段纯数字版本，缺省段按 0 比较 | UpdateChecker.Parse、TryParseTag、Normalize | `RejectsMalformedVersions`、`UsesOnlyOfficialUrlAndComparesNumericVersions`、`InvalidResponsesNeverAdvanceLastSuccess` |
| 95 | 共享有超时和响应大小限制的客户端，禁用自动重定向，拒绝无效 UTF-8 或重复字段 | UpdateChecker.CreateClient、Client、Parse | `RejectsOversizedMalformedAndAmbiguousResponses`，检查 `CreateClient` 配置 |
| 96 | 仅在成功解析正式版本后记录时间，异常响应不再推迟下次检查 | UpdateChecker.FetchAsync | `InvalidResponsesNeverAdvanceLastSuccess` |
| 97 | 原子写入更新时间，处理损坏状态文件、不可写目录和时钟回拨 | UpdateChecker.SaveState、IsDue、UpdateChecker.LoadState | `UnwritableStateStillRemembersSuccessfulChecks`、`StateSurvivesRestartAndClockRollback` |
| 98 | 合并手动与后台并发下载，手动检查优先展示结果，避免双弹窗 | UpdateChecker.Request、Services/UpdateService.ShowPending | `ConcurrentChecksShareOneRequestAndManualOwnsPrompt` |
| 99 | 运行期间每小时判断到期，失败后退避，重复应用相同设置不触发重试，允许立即手动重试 | Services/UpdateService.Configure、TickAsync | `AutomaticFailureCoolsDownButManualRetryIsImmediate` |
| 100 | 托盘隐藏时暂存通知，窗口恢复时只显示一次，停用或退出时作废在途结果 | Services/UpdateService.Configure、ShowPending、TickAsync | `HiddenResultsAppearOnceUnlessSupersededByManualCheck`、`DisablingWhileInFlightDropsPromptEvenAfterReEnabling` |
