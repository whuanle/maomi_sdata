# store — TDD

> 关联：[sdd](sdd.md) · [bdd](bdd.md) · [sop](sop.md)

| 场景 | 验证物 | 结果（日期） |
|---|---|---|
| @STORE-PF21 | `ManagedTableCountTests.PrefixCounts_MatchManagedTablesBeforeAndAfterDroppingAView` | 2026-11-30 本地与 154 的真实 DuckDB 均通过，覆盖旧宽表、归档与日视图、删除、大小写、重复和重叠前缀 |
| @STORE-PF22 | `IngestBufferTelemetryTests.BufferedKinds_*` | 2026-11-30 本地与 154 均验证多类型混合、批量拒绝、读出、MQ 通道满后等待与取消、回执和字节预算归零 |
| @STORE-PF23 | `IngestByteReservationTests.Commit_ReleasesTheAdmissionReservation`、`FailedFlush_HoldsTheReservationUntilTheRetriedCommit` | 2026-11-30 基线五项复现预算残留或负数，候选本地 37/37，154 通过 36 项并跳过 macOS 原生用例。覆盖真实 DuckDB 提交、同一对象重复准入、失败保留与重试 |
| @STORE-PF24 | `IngestByteReservationTests.WaitingRecords_ResumeOnlyWhenTheirBytesFitAfterResize`、`CanceledWaiter_DoesNotBlockAnotherFromUsingNewBudget`、`Commit_ReleasesBudgetForWaitingMqRecordBeforeItsOwnReceipt` | 2026-11-30 本地 40/40，154 通过 39 项并跳过 macOS 原生用例。验证大小记录分批恢复、取消隔离及真实写入器提交后恢复 |
| @STORE-PF25 | `IngestBatchWakeupTests.LowWaterWait_FlushesOrCancelsWhenItsConditionChanges` | 2026-11-30 基线两个迟到 MQ 场景回执超时。候选本地 45/45，154 通过 44 项并跳过 macOS 原生用例。真实 DuckDB 覆盖 MQ 到达、预算占满、半批、截止和停止 |
| @STORE-PF26 | `IngestPayloadBudgetTests` | 2026-11-30 基线五项失败。本地 50/50，154 通过 49 项并跳过 macOS 原生用例。覆盖四类 UTF-8 预算边界、回放 beacon 429/204 和真实 DuckDB 提交后清账 |
| @STORE-PF27 | `IngestBatchLifetimeTests.IdleWriter_ReleasesCommittedPayloadsBeforeAnotherBatchArrives` | 2026-11-30 基线复现空闲保留，本地 51/51，154 通过 50 项并跳过 macOS 原生用例。验证真实 DuckDB 提交、预算清账及无后续入队时载荷可回收 |
| @STORE-PF28 | `MqByteCeilingTests.PersistLogs_RejectsOversizedTrailingRecordBeforeAnyAdmission`、`AtHardCeiling_WaitsForResizeAndKeepsItsReceipt` | 2026-11-30 本地 54/54，154 通过 53 项并跳过 macOS 原生用例。覆盖超限整条消息未入队和达到上限的记录扩容后恢复 |
| @STORE-PF29 | `AdaptiveMqBudgetTests` | 2026-11-30 基线 4 项复现，本地 60/60，154 通过 59 项并跳过 macOS 原生用例。覆盖空队列扩容、内存安全线、取消及并发同大小等待者、临时余量不足和常规水位扩容 |
| @STORE-PF30 | `HttpIngestBatchAdmissionTests`、`MqPersistenceTests.BatchEnqueuePreservesAcceptedAndDroppedCounts` | 2026-11-30 本地 Monitor 71/71，154 70 项通过并跳过 macOS 专属用例。覆盖条数、字节、MQ 占用通道及整批预留回滚 |
| @STORE-CACHE1 | `CachedQueryDslExecutorTests` | 2026-11-29：定向 2/2 通过，覆盖固定范围复用、滚动范围隔离与列式响应 |
| @STORE-PF01 写入与维护观测 | `RollupTests.Backfill_Idempotent_Window`、`RollupRetention_RemovesExpiredBucketsButKeepsBoundaryAndPermanent`、`ArchiveTests.Archive_Idempotent_LedgerAndDrop`、`Retention_ThreeSegments_DropsOnlyArchivedExpired`、`LegacyMode_DropsDirectly_WithoutLedger` | 2026-11-21：Store Rollup/归档/保留定向测试 14/14；验证写/查/源/表锁、摄取阶段、rollup/归档/保留耗时及行/工作量计数器；Monitor 输出测试另 22 通过、1 平台跳过 |
| @STORE-PF07 源切换独占锁持有时间与锁外冷对象删除 | `RollupTests.SourceSwitchLease_RecordsHoldDuration`、`ArchiveTests.Retention_ExpiredObjectDelete_DoesNotHoldSourceLockAndRetries`、`MonitorControllerTests.Metrics_ReportsGcAndAvailableStorageSamples` | 2026-11-21：持锁期间可观测；阻塞对象删除时新查询无需等待，删除目标在台账候选中暂时隐藏；故障后对象与台账恢复可见，第二轮重试清理成功。归档/保留类 17/17；p99 性能分布仍待 PF02/PF03 对照 |
| @STORE-PF05 独立维护门 | `DuckDbResourceTests.MaintenanceBudget_SerializesAndCancellationReleasesPermit`、`ArchiveTests`、`RollupTests`、`DuckDbResourceTests.MixedWorkload_RepeatedQueriesRollupAndCheckpointRemainUsable` | 2026-11-21：维护门并发上限 1、取消释放、维护等待直方图可观测；Rollup/归档/保留三类定向回归 40/40。128 MB 混合低内存对照及 PF02 A/B 压测待后续 |
| @STORE-PF06 冻结批次归档降锁 | `ArchiveTests.Archive_CopyAndIndex_DoNotAcquireWriteGate`、归档/生命周期测试类 | 2026-11-21：冻结表在写门持有时仍可完成 Parquet COPY 与词项索引构建；归档与生命周期用例 18/18。S3 上传与真实写门持有 p99 待集成压测 |
| @STORE-PF04 rollup 水位迟到窗口与故障恢复 | `RollupTests.Backfill_RecomputesOnlyLateWindowBuckets`、`Backfill_InsertFailure_RollsBackDeletedBucket`、`Backfill_WatermarkFailure_RollsBackAndRecoversAfterRestart` | 2026-11-21：迟到窗口用例改为关闭并重开 DuckDB 管理器后验证；水位约束故障注入验证最后桶更新与水位原子回滚，重启后移除故障并重试成功；RollupTests 12/12。进程强杀和性能压测仍待验 |
| @STORE-PF09 MQ 单批回执与立即刷写 | `MqPersistenceTests.PersistLogsAsync_UsesOneReceiptForTheBatch`、`ReceiptCompletesOnlyAfterWriterCommits` | 2026-11-21：Rollup/MQ 定向测试 23/23 通过。消费者侧批量流水线与吞吐压测未做 |
| 性能：写入表名缓存 / 日志分页下推 / 总览批量 count | `LogSourceTests.QueryAsync_OffsetPaging_ReturnsSecondPage`、`QueryOverviewCommandHandlerTests`、`AlertPerformance_MixedSearchAndIngest_Sample` | 2026-11-20：Store 全量 305/305、Monitor 21 通过 1 平台跳过；分页回归专项 1/1；基线样本（10 万行，threads=2）搜索 P95 约 3–4ms、摄取约 3.5–6.9 万行/秒（单机抖动大，非严格 AB 对比）。未改动运行实例 |
| @STORE-S36–38 根因与持续运行 | `DuckDbMemoryRootCauseTests`、`RollupTests`、`DuckDbResourceTests`；[复盘及实验](memory-root-cause.md) | 2026-11-20：Store全量304/304、专项24/24，补充事务插入失败回滚后聚合专项10/10；Ingest130/130；Monitor首轮20通过1失败1跳过（MqRuntime并发枚举越界），复跑21通过1平台跳过；前端相关20/20及typecheck通过。未部署/未访问业务库，测试不替代长期生产压力验收 |
| @STORE-MEM1/MEM2 内存热更新及启动恢复 | `DuckDbMemorySettingsTests`、`StoreInitializerTests.Start_PersistedMemoryLimit_AppliesBeforeBootstrap`、`DuckDbSettingsIntegrationTests` | 2026-11-20：Store全量293/293，真实DuckDB参数绑定/已有与新连接共享/调小/线程不变通过；隔离HTTP及重启恢复1/1通过，Monitor21通过1跳过。未部署或改动运行实例 |
| @STORE-S31–35 | `DuckDbResourceTests`、`MqPersistenceTests`、`LogSourceTests`：并发预算/取消、写门、列缓存、真实低内存及失败重试 | 2026-11-20：专项23/23、查询/聚合/归档扩展90/90通过（临时构建入口排除未完成的SettingsTests）；完整Store运行出现既有取消异常类型断言失败后长期未完成并停止。Ingest/Monitor受GetDuckDb测试替身编译阻塞；未重启或做生产压力验收 |
| @STORE-ARCH7/8 一天 UTC 边界、S3 目录分支 | `ArchiveTests.Archive_OneDay_ArchivesYesterdayButNotToday`、`Archive_S3Destination_SkipsLocalDirectoryPreparation`；归档/设置专项 18/18、Store 全量 146/146 | 通过（2026-11-18）；首次测试发现夹具 UTC 日期隐式本地转换已修正；真实 S3 上传仍待部署登录后验收 |
| @STORE-AGENT1 | `StoreIntegrationTests.AgentAnalysis_QueriesColdFamiliesAcrossUtcMidnight`、`AgentAnalysis_RealHttpMcpCallsUseDuckDbAndRejectUnsafeRequests` | 2026-11-20：六类本地冷热/跨日和真实HTTP MCP通过；Store最终256/256；真实S3仍待验收，详见[Agents验证](../agents/tdd.md) |
| @STORE-S30 | `AnalyticsSearchSqlTests.AlertCount_*`、`DuckDbCancellationTests`；[告警验证](../alerts/tdd.md) | 通过（2026-11-19）；仅本机热数据样本，不代表生产零影响 |
| @STORE-RES1–3 | `StorageMetricsTests`（真实临时库、磁盘匹配、S3 分页/失败/超时/配置切换） | 2026-11-18 资源专项 7/7 通过；Store 全量 138/139，指标聚合预期 12/实际 11.25 的失败保留 |
| @STORE-RES4/RES5 | `ResourceDictionaryTests` | 2026-11-29：实际 DuckDB 定向 3/3 通过，覆盖跨日志与链路、跨日、冻结重建和写入失败重试 |
| @STORE-S1 | `tests/SData.Store.Tests/StoreIntegrationTests.Log_WriteThenQuery_RoundTrip` | 通过（2026-11-15） |
| @STORE-S2 | `StoreIntegrationTests.Trace_WriteThenGetTrace_RoundTrip` | 通过（2026-11-15） |
| @STORE-S3 | `StoreIntegrationTests.Metric_WriteThenAggregate_RoundTrip` | 通过（2026-11-15） |
| @STORE-S4 | `StoreIntegrationTests.Telemetry_WriteThenQuery_RoundTrip` | 通过（2026-11-15） |
| @STORE-S5 | `StoreIntegrationTests.Analytics_RejectsWrite_AllowsSelect` | 通过（2026-11-15） |
| @STORE-S6 | 手工验证（可写 e2e 脚本补充） | 未自动化 |
| @STORE-DSL1–4 | `QueryDslTests`（26 例）+ `QueryDslExecutorTests`（4 例） | 通过（2026-11-15，T310/T311） |
| @STORE-DSL5 | `QueryDslTests` 比较操作符 4 例（数值 gt/lte 绑定、JSON TRY_CAST、字符串拒绝、时间 lt）+ `Execute_MetricsValueGt` | 通过（2026-11-16，统一搜索页） |
| @STORE-ARCH1–3 | `ArchiveTests`（3 例）+ `tests/SData.Database.Tests/ColdArchiveTests` | 通过（2026-11-15，T512） |
| @STORE-COLD-E2E | MinIO 真实 S3 归档一致性 + S3 超期对象清理（清单见 sop 冷存储对接） | e2e 待集成窗（T513；本地冷目录路径已由 ArchiveTests 覆盖） |
| @STORE-ARCH4 | `ArchiveTests.Archive_SortedParquet_WithId_AndTermIndexMirror` + `ColdTermIndex_ExtractAndKeyRules` | 通过（2026-11-16，T514/T516） |
| @STORE-ARCH5 | `ArchiveTests.Archive_HourlyGranularity_ShardedObjectsAndLedger` | 通过（2026-11-16，T517） |
| @STORE-COLD1 | `TableResolverTests.Resolve_LedgerRows_EmitPerDayColdFiles` + `Resolve_NoS3_NoLedger_LocalColdDirFallback` | 通过（2026-11-16，T515） |
| @STORE-COLD2 | `ColdCacheTests.Warm_LocalObject_HitThenLruEviction` | 通过（2026-11-16，T515） |
| @STORE-COLD3 | `TableResolverTests.Resolve_Keyword_PrunesColdFilesByTermIndex` | 通过（2026-11-16，T516） |
| @STORE-COLD4 | `TableResolverTests.Resolve_ConfiguredUnreachable_FailOpenSkipsColdGlob` | 通过（2026-11-17；原 `Resolve_Configured_EmitsDomainGlob` 按验存 fail-open 语义重写）。零命中分支与验存异常分支共用同一跳过逻辑；真桶空桶验证归入 sop 冷存储对接清单第 3 步（e2e 窗） |
| @STORE-COLD6 | `TableResolverTests.Resolve_ProbeBroken_CircuitSkipsRepeatProbesWithinWindow` | 通过（2026-11-17；验存探测按窗口缓存 + 异常熔断，修复 S3 故障时逐查询付探测延迟导致搜索页极慢） |
| @STORE-COLD5 | `StoreInitializerTests.Start_PersistedS3Override_RebuildsRuntimeSecret` + `Start_NoS3_NoSecretCreated` | 通过（2026-11-17；修复设置页 S3 配置重启后 DuckDB SECRET 丢失 → 查询走默认 AWS 端点报 NoSuchBucket） |
| @STORE-ARCH6 | 同 @STORE-COLD-E2E（MinIO 集成窗） | e2e 待集成窗（T518） |
| @STORE-ARCH12/14 | `ArchiveTests.Archive_ShardPlan_LocalAlwaysS3WhenConfigured`、`Archive_UsesRuntimeS3OverrideForObjectKeys`、`Archive_DualWrite_S3Failure_FailsWholeBatch` | 通过（2026-11-22，冷备双写并存：分片计划纯函数、运行时双目的地覆盖、S3 不可达时全有或全无失败语义与本地先行落盘） |
| @STORE-ARCH13 | 同 @STORE-COLD-E2E（MinIO 集成窗） | e2e 待集成窗（真实 S3 双写一致性；本地侧行为已由 ARCH12/14 覆盖） |
| @STORE-COLD7 | `TableResolverTests.Resolve_DualWriteShard_PrefersLocalOverS3`、`Resolve_S3OnlyShard_StillResolvesS3Path` | 通过（2026-11-22，双写分片本地优先去重防重复扫描 + S3-only 历史分片兼容） |
| @STORE-MQ5 | `MqRetryNotificationTests.QueueCooldownSurvivesWorkerRestartAndStageChanges`、`NotificationSchemaTests` | 冷却持久化/阶段去重/失败预算/渠道停用及旧库补表通过（2026-11-20）；无真实通知外发 |
| @STORE-MQ4 | `MqPersistenceTests`（旧表重复补列、诊断往返、writer 安全故障与恢复） | 通过（2026-11-19，消费存储专项 5/5） |
| @STORE-MQ3 | `MqPersistenceTests.ConsumptionSamplesRoundTripAcrossDaysWithBoundParameters` | 通过（2026-11-19，消费存储专项 4/4）；本次未执行真实 broker 故障注入 |
| @STORE-MQ1 | `MqPersistenceTests`（3 例） | 回执提交、真实并发满载与取消通过（2026-11-18） |
| @STORE-JSONDISC | `AnalyticsSearchSqlTests`（FacetKeysSql/FacetValuesSql 抽样与转义 + JsonNestedPathParam 互不串查 / ChildKeysSql 子属性枚举 / JsonProjectionQuotedAlias 列别名，真实 DuckDB 28/28） | 通过（2026-11-18，支撑 logs @LOGS-UI-JSONDISC1/2） |
| @STORE-MQ2 | `LogSourceTests.LegacyLogTable_MigratedWithSource`（迁移后 Appender 追加） | 通过，定向回归 7/7（2026-11-18） |
| MQ 最终回归 | Store 128/128；`Metric_WriteThenAggregate_RoundTrip` 曾在全量中偶发失败，单项及全量复跑通过，原因未定位 | 如实保留偶发记录（2026-11-18） |
| @STORE-S8 | `AnalyticsSearchSqlTests.SessionsToken_ExecutesReadOnlyBoundQuery` | 通过（2026-11-18，Store 全量 132/132） |
| @STORE-S9 | `dotnet watch --project src/SData/SData.csproj --list` + MSBuild Content/None 元数据核对 | 通过（2026-11-19）：数据目录不在监听列表，12 个数据文件均为 Watch=false，Program.cs 仍被监听，appsettings 默认元数据不变；未启动服务实测 |
| 回归基线 | `dotnet test tests/SData.Store.Tests` 120/120 + `SData.Database.Tests` 17/17 | 通过（2026-11-17） |
| 四类归档、迟到补报、失败重试与重启恢复 | `ArchiveLifecycleTests.cs` + Store 全量；设置页/API 测试 | 2026-11-19：Store 153/153、Metrics 46/46，前端相关 7/7，前端构建通过；未重启部署新后端，真实 S3 四类验收待部署 |
