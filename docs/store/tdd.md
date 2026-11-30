# store — TDD

> 关联：[sdd](sdd.md) · [bdd](bdd.md) · [sop](sop.md)

| 场景 | 验证物 | 结果（日期） |
|---|---|---|
| @STORE-PF21 | `IngestBufferBudgetTests` | 2026-11-29：定向 2/2，覆盖写入后原额释放以及条数不足时的整批拒绝 |
| @STORE-PF22 | `ManagedTableCountTests.PrefixCounts_MatchManagedTablesBeforeAndAfterDroppingAView` | 2026-11-30 本地与 154 的真实 DuckDB 均通过，覆盖旧宽表、归档与日视图、删除、大小写、重复和重叠前缀 |
| @STORE-CACHE1 | `CachedQueryDslExecutorTests` | 2026-11-29：定向 2/2 通过，覆盖固定范围复用、滚动范围隔离与列式响应 |
| @STORE-PF01 写入与维护观测 | `RollupTests.Backfill_Idempotent_Window`、`RollupRetention_RemovesExpiredBucketsButKeepsBoundaryAndPermanent`、`ArchiveTests.Archive_Idempotent_LedgerAndDrop`、`Retention_ThreeSegments_DropsOnlyArchivedExpired`、`LegacyMode_DropsDirectly_WithoutLedger` | 2026-11-21：Store Rollup/归档/保留定向测试 14/14；验证写/查/源/表锁、摄取阶段、rollup/归档/保留耗时及行/工作量计数器；Monitor 输出测试另 22 通过、1 平台跳过 |
| @STORE-PF07 源切换独占锁持有时间与锁外冷对象删除 | `RollupTests.SourceSwitchLease_RecordsHoldDuration`、`ArchiveTests.Retention_ExpiredObjectDelete_DoesNotHoldSourceLockAndRetries`、`MonitorControllerTests.Metrics_ReportsGcAndAvailableStorageSamples` | 2026-11-21：持锁期间可观测；阻塞对象删除时新查询无需等待，删除目标在台账候选中暂时隐藏；故障后对象与台账恢复可见，第二轮重试清理成功。归档/保留类 17/17；p99 性能分布仍待 PF02/PF03 对照 |
| @STORE-PF05 独立维护门 | `DuckDbResourceTests.MaintenanceBudget_SerializesAndCancellationReleasesPermit`、`ArchiveTests`、`RollupTests`、`DuckDbResourceTests.MixedWorkload_RepeatedQueriesRollupAndCheckpointRemainUsable` | 2026-11-21：维护门并发上限 1、取消释放、维护等待直方图可观测；Rollup/归档/保留三类定向回归 40/40。128 MB 混合低内存对照及 PF02 A/B 压测待后续 |
| @STORE-PF06 冻结批次归档降锁 | `ArchiveTests.Archive_CopyAndIndex_DoNotAcquireWriteGate`、归档/生命周期测试类 | 2026-11-21：冻结表在写门持有时仍可完成 Parquet COPY 与词项索引构建；归档与生命周期用例 18/18。S3 上传与真实写门持有 p99 待集成压测 |
| @STORE-PF04 rollup 水位迟到窗口与故障恢复 | `RollupTests.Backfill_RecomputesOnlyLateWindowBuckets`、`Backfill_InsertFailure_RollsBackDeletedBucket`、`Backfill_WatermarkFailure_RollsBackAndRecoversAfterRestart` | 2026-11-21：迟到窗口用例改为关闭并重开 DuckDB 管理器后验证；水位约束故障注入验证最后桶更新与水位原子回滚，重启后移除故障并重试成功；RollupTests 12/12。进程强杀和性能压测仍待验 |
| @STORE-ROLLUP1 | `RollupBucketBoundaryTests` 及 `RollupTests` | 2026-11-29 本地和 154 专项各 15/15。验证整点与 UTC 午夜、旧版重复与开桶、迟到数据、关闭并重开数据库、重复运行及下一小时关闭 |
| @STORE-PF09 MQ 单批回执与立即刷写 | `MqPersistenceTests.PersistLogsAsync_UsesOneReceiptForTheBatch`、`ReceiptCompletesOnlyAfterWriterCommits` | 2026-11-21：Rollup/MQ 定向测试 23/23 通过。消费者侧批量流水线与吞吐压测未做 |
| 性能：写入表名缓存 / 日志分页下推 / 总览批量 count | `LogSourceTests.QueryAsync_OffsetPaging_ReturnsSecondPage`、`QueryOverviewCommandHandlerTests`、`AlertPerformance_MixedSearchAndIngest_Sample` | 2026-11-20：Store 全量 305/305、Monitor 21 通过 1 平台跳过；分页回归专项 1/1；基线样本（10 万行，threads=2）搜索 P95 约 3–4ms、摄取约 3.5–6.9 万行/秒（单机抖动大，非严格 AB 对比）。未改动运行实例 |
| @STORE-S36–38 根因与持续运行 | `DuckDbMemoryRootCauseTests`、`RollupTests`、`DuckDbResourceTests`；[复盘及实验](memory-root-cause.md) | 2026-11-20：Store全量304/304、专项24/24，补充事务插入失败回滚后聚合专项10/10；Ingest130/130；Monitor首轮20通过1失败1跳过（MqRuntime并发枚举越界），复跑21通过1平台跳过；前端相关20/20及typecheck通过。未部署/未访问业务库，测试不替代长期生产压力验收 |
| @STORE-S39 | `QueryDslExecutorTests.ExecuteAsync_LogsRaw_ReturnsRows`、`CachedQueryDslExecutorTests` | 2026-11-29：临时 DuckDB 的 DSL 定向回归 39/39 通过。154 的日志和链路对象行及日志列式行内容一致 |
| @STORE-MEM1/MEM2 内存热更新及启动恢复 | `DuckDbMemorySettingsTests`、`StoreInitializerTests.Start_PersistedMemoryLimit_AppliesBeforeBootstrap`、`DuckDbSettingsIntegrationTests` | 2026-11-20：Store全量293/293，真实DuckDB参数绑定/已有与新连接共享/调小/线程不变通过；隔离HTTP及重启恢复1/1通过，Monitor21通过1跳过。未部署或改动运行实例 |
| @STORE-S31–35 | `DuckDbResourceTests`、`MqPersistenceTests`、`LogSourceTests`：并发预算/取消、写门、列缓存、真实低内存及失败重试 | 2026-11-20：专项23/23、查询/聚合/归档扩展90/90通过（临时构建入口排除未完成的SettingsTests）；完整Store运行出现既有取消异常类型断言失败后长期未完成并停止。Ingest/Monitor受GetDuckDb测试替身编译阻塞；未重启或做生产压力验收 |
| @STORE-ARCH7/8 一天 UTC 边界、S3 目录分支 | `ArchiveTests.Archive_OneDay_ArchivesYesterdayButNotToday`、`Archive_S3Destination_SkipsLocalDirectoryPreparation`；归档/设置专项 18/18、Store 全量 146/146 | 通过（2026-11-18）；首次测试发现夹具 UTC 日期隐式本地转换已修正；真实 S3 上传仍待部署登录后验收 |
| @STORE-AGENT1 | `StoreIntegrationTests.AgentAnalysis_QueriesColdFamiliesAcrossUtcMidnight`、`AgentAnalysis_RealHttpMcpCallsUseDuckDbAndRejectUnsafeRequests` | 2026-11-20：六类本地冷热/跨日和真实HTTP MCP通过；Store最终256/256；真实S3仍待验收，详见[Agents验证](../agents/tdd.md) |
| @STORE-S30 | `AnalyticsSearchSqlTests.AlertCount_*`、`DuckDbCancellationTests`；[告警验证](../alerts/tdd.md) | 通过（2026-11-19）；仅本机热数据样本，不代表生产零影响 |
| @STORE-RES1–3 | `StorageMetricsTests`（真实临时库、磁盘匹配、S3 分页/失败/超时/配置切换） | 2026-11-18 资源专项 7/7 通过；Store 全量 138/139，指标聚合预期 12/实际 11.25 的失败保留 |
| @STORE-TRACE-FREEZE1 | `TracePartitionFreezeTests` | 2026-11-29：真实 DuckDB 验证索引启用与禁用、冻结失败回滚及迟到数据重建分区 |
| @STORE-RES4/RES5 | `ResourceDictionaryTests` | 2026-11-29：实际 DuckDB 定向 3/3 通过，覆盖跨日志与链路、跨日、冻结重建和写入失败重试 |
| @STORE-S1 | `tests/SData.Store.Tests/StoreIntegrationTests.Log_WriteThenQuery_RoundTrip` | 通过（2026-11-15） |
| @STORE-S2 | `StoreIntegrationTests.Trace_WriteThenGetTrace_RoundTrip` | 通过（2026-11-15） |
| @STORE-S3 | `StoreIntegrationTests.Metric_WriteThenAggregate_RoundTrip` | 2026-11-29：固定时间验证同桶均值及跨桶两个均值，各桶开始时间均匹配 |
| @STORE-S4 | `StoreIntegrationTests.Telemetry_WriteThenQuery_RoundTrip` | 通过（2026-11-15） |
| @STORE-S5 | `StoreIntegrationTests.Analytics_RejectsWrite_AllowsSelect` | 通过（2026-11-15） |
| @STORE-S6 | 手工验证（可写 e2e 脚本补充） | 未自动化 |
| @STORE-DSL6 | `QueryDslLiteralMatchTests` | 2026-11-29：真实 DuckDB 3/3，通过百分号、下划线、反斜杠和中文匹配验证 |
| @STORE-DSL1–4 | `QueryDslTests`（26 例）+ `QueryDslExecutorTests`（4 例） | 通过（2026-11-15，T310/T311） |
| @STORE-DSL7 | `QueryDslExecutorTests.ExecuteAsync_LogsNullableResult_SerializesAsJsonNull` | 2026-11-29：两种响应均复现数据库空值序列化为 JSON 对象的缺陷，修复后真实 DuckDB 回归返回 JSON null |
| @STORE-DSL5 | `QueryDslTests` 比较操作符 4 例（数值 gt/lte 绑定、JSON TRY_CAST、字符串拒绝、时间 lt）+ `Execute_MetricsValueGt` | 通过（2026-11-16，统一搜索页） |
| @STORE-DSL9 | `QueryDslTests.Execute_MetricsBucketAvg` 和 `QueryDslExecutorTests.ExecuteAsync_MetricsBucket_ReturnsAggregateColumns` | 本地与 154 各 4/4。固定 UTC 时间，每条路径覆盖同桶、整点跨桶及期望桶时间 |
| Store 回归工程 | `dotnet test tests/SData.Store.Tests/SData.Store.Tests.csproj -c Release` | 2026-11-29：312/312，通过真实 DuckDB、SQLite 与本地 HTTP 夹具；测试沿用自动调参接口和视图门面，包含链路冻结修复 |
| @STORE-ARCH1–3 | `ArchiveTests`（3 例）+ `tests/SData.Database.Tests/ColdArchiveTests` | 通过（2026-11-15，T512） |
| @STORE-COLD-E2E | MinIO 真实 S3 归档一致性 + S3 超期对象清理（清单见 sop 冷存储对接） | e2e 待集成窗（T513；本地冷目录路径已由 ArchiveTests 覆盖） |
| @STORE-ARCH4 | `ArchiveTests.Archive_SortedParquet_WithId_AndTermIndexMirror` + `ColdTermIndex_ExtractAndKeyRules` | 通过（2026-11-16，T514/T516） |
| @STORE-ARCH5 | `ArchiveTests.Archive_HourlyGranularity_ShardedObjectsAndLedger` | 通过（2026-11-16，T517） |
| @STORE-COLD1 | `TableResolverTests.Resolve_LedgerRows_EmitPerDayColdFiles` + `Resolve_NoS3_NoLedger_LocalColdDirFallback` | 通过（2026-11-16，T515） |
| @STORE-COLD2 | `ColdCacheTests.Warm_LocalObject_HitThenLruEviction` | 通过（2026-11-16，T515） |
| @STORE-COLD10 | `ColdCacheWarmQueueTests.DuplicateRequestsLeaveRoomForOtherObjects`、`FailedAndFullQueueRequestsCanBeRetried` | 通过（2026-11-29）；另在 154 用受控对象存储替身验证下载期间的预热分配和其他对象的完成数 |
| @STORE-COLD12 | `ColdCacheWarmQueueTests.DisablingCacheDiscardsQueuedAndUnpublishedWarms` | 验证关闭期间清理临时文件、跳过队列下载及重新启用后的同键预热 |
| @STORE-COLD3 | `TableResolverTests.Resolve_Keyword_PrunesColdFilesByTermIndex` | 通过（2026-11-16，T516） |
| @STORE-COLD4 | `TableResolverTests.Resolve_ConfiguredUnreachable_FailOpenSkipsColdGlob` | 通过（2026-11-17；原 `Resolve_Configured_EmitsDomainGlob` 按验存 fail-open 语义重写）。零命中分支与验存异常分支共用同一跳过逻辑；真桶空桶验证归入 sop 冷存储对接清单第 3 步（e2e 窗） |
| @STORE-COLD6 | `TableResolverTests.Resolve_ProbeBroken_CircuitSkipsRepeatProbesWithinWindow` | 通过（2026-11-17；验存探测按窗口缓存 + 异常熔断，修复 S3 故障时逐查询付探测延迟导致搜索页极慢） |
| @STORE-COLD8/COLD9 | `TableResolverTests` | 2026-11-29：解析回归 12/12 通过，覆盖小时边界、旧台账兼容及裁剪后预热 |
| @STORE-COLD5 | `StoreInitializerTests.Start_PersistedS3Override_RebuildsRuntimeSecret` + `Start_NoS3_NoSecretCreated` | 通过（2026-11-17；修复设置页 S3 配置重启后 DuckDB SECRET 丢失 → 查询走默认 AWS 端点报 NoSuchBucket） |
| @STORE-ARCH6 | 同 @STORE-COLD-E2E（MinIO 集成窗） | e2e 待集成窗（T518） |
| @STORE-ARCH12/14 | `ArchiveTests.Archive_ShardPlan_LocalAlwaysS3WhenConfigured`、`Archive_UsesRuntimeS3OverrideForObjectKeys`、`Archive_DualWrite_S3Failure_FailsWholeBatch` | 通过（2026-11-22，冷备双写并存：分片计划纯函数、运行时双目的地覆盖、S3 不可达时全有或全无失败语义与本地先行落盘） |
| @STORE-ARCH13 | 同 @STORE-COLD-E2E（MinIO 集成窗） | e2e 待集成窗（真实 S3 双写一致性；本地侧行为已由 ARCH12/14 覆盖） |
| @STORE-ARCH15 | `S3ReadReloadTests` 的归档与保留用例、`ColdArchiveTests.SchemaReconcilerAddsNullableEndpointWithoutAttributingHistory` | 真实 DuckDB Parquet、SQLite 和受控 S3 HTTP 端点覆盖配置应用、在途归档、重启、旧库加列、主文件与索引删除 |
| @STORE-COLD7 | `TableResolverTests.Resolve_DualWriteShard_PrefersLocalOverS3`、`Resolve_S3OnlyShard_StillResolvesS3Path` | 通过（2026-11-22，双写分片本地优先去重防重复扫描 + S3-only 历史分片兼容） |
| @STORE-MQ5 | `MqRetryNotificationTests.QueueCooldownSurvivesWorkerRestartAndStageChanges`、`NotificationSchemaTests` | 冷却持久化/阶段去重/失败预算/渠道停用及旧库补表通过（2026-11-20）；无真实通知外发 |
| @STORE-MQ4 | `MqPersistenceTests`（旧表重复补列、诊断往返、writer 安全故障与恢复） | 通过（2026-11-19，消费存储专项 5/5） |
| @STORE-MQ3 | `MqPersistenceTests.ConsumptionSamplesRoundTripAcrossDaysWithBoundParameters` | 通过（2026-11-19，消费存储专项 4/4）；本次未执行真实 broker 故障注入 |
| @STORE-MQ1 | `MqPersistenceTests`（3 例） | 回执提交、真实并发满载与取消通过（2026-11-18） |
| @STORE-MQ6 | `MqFlushWindowTests.PersistLogsAsync_DuringLowWaterWait_FlushesWithoutWaitingForWindow` | 2026-11-29：已进入低水位时提交待回执日志，基线等回执超时，修复后在限定时间内完成并回读同批两条日志 |
| @STORE-JSONDISC | `AnalyticsSearchSqlTests`（FacetKeysSql/FacetValuesSql 抽样与转义 + JsonNestedPathParam 互不串查 / ChildKeysSql 子属性枚举 / JsonProjectionQuotedAlias 列别名，真实 DuckDB 28/28） | 通过（2026-11-18，支撑 logs @LOGS-UI-JSONDISC1/2） |
| @STORE-MQ2 | `LogSourceTests.LegacyLogTable_MigratedWithSource`（迁移后 Appender 追加） | 通过，定向回归 7/7（2026-11-18） |
| MQ 最终回归 | Store 128/128；`Metric_WriteThenAggregate_RoundTrip` 曾在全量中偶发失败，单项及全量复跑通过，原因未定位 | 如实保留偶发记录（2026-11-18） |
| @STORE-S8 | `AnalyticsSearchSqlTests.SessionsToken_ExecutesReadOnlyBoundQuery` | 通过（2026-11-18，Store 全量 132/132） |
| @STORE-DSL8 | `HotAggregateTests` | 2026-11-29：定向 3/3。真实 DuckDB 验证冷热混查、历史重复字典编号、缺少资源和半开时间边界，链路分桶用例检查资源字段回退路径 |
| @STORE-S9 | `dotnet watch --project src/SData/SData.csproj --list` + MSBuild Content/None 元数据核对 | 通过（2026-11-19）：数据目录不在监听列表，12 个数据文件均为 Watch=false，Program.cs 仍被监听，appsettings 默认元数据不变；未启动服务实测 |
| 回归基线 | `dotnet test tests/SData.Store.Tests` 120/120 + `SData.Database.Tests` 17/17 | 通过（2026-11-17） |
| @STORE-COLD11 | `ColdCacheAccountingTests.ConcurrentDiskCacheHitsChargeEachObjectOnce` | 通过（2026-11-29）；并发重建后按磁盘字节计量，缓存失效后回到零 |
| @STORE-COLD13 | `ColdCacheIdentityTests` | 实际 DuckDB Parquet 验证跨桶和前缀隔离、重启回读、单键失效，以及旧布局忽略后重新预热 |
| @STORE-COLD14 | `S3ReadReloadTests` 的缓存用例 | 实际 SQLite 保存、AWS SDK 与双回环 HTTP 端点验证同键切换、在途下载隔离、旧队列跳过、停用、切回及磁盘回读 |
| @STORE-COLD15 | `S3ReadReloadTests.ColdQueryKeepsAppliedRouteThroughExecutionAndExcludesPreviousLedger`、两个查询缓存的 `S3SourceChangeRefreshesCachedResult` 用例 | 实际 SQLite 台账、两个回环 S3 对端和 DuckDB Parquet 验证切换前后的查询、历史兼容、禁用与缓存换代 |
| @STORE-COLD16 | `S3ReadReloadTests` 的三组并发探测及两个取消用例 | 真实 DuckDB 与回环 S3 验证八路并发命中、空桶和拒绝访问，覆盖等候取消、探测取消及双向切换 |
| @STORE-COLD17 | `MissingLocalArchiveUsesItsS3Replica`、`MissingLocalArchiveRejectsUnmatchedS3Replica` | 实际 Parquet 验证本地缺盘、S3 回源、本地恢复、历史台账兼容，以及端点、日期和行数不匹配时排除副本 |
| @STORE-COLD18 | `ColdLedgerWindowHonorsUtcBoundsAndDomainPresence`、`PublishedFrozenBatchUsesVisibleLedgerOutsideQueryWindow` | 实际 SQLite 与 DuckDB 验证跨 UTC 午夜、右边界、全域台账兜底资格、保留隐藏及窗外已发布冻结批次 |
| @STORE-COLD19 | `DuckDbArchiveCatalogTests` | 实际 DuckDB 覆盖指标物理表、日志及链路视图的冻结排序、边界、发布隐藏、重启恢复及删除，验证取消重试和伴生表删除失败时回滚 |
| @STORE-COLD20 | `BlockedLegacyTraceFreezePreservesIndexesAndAllowsRetryAfterRestart`、`LegacyTraceFreezeKeepsArchivedRowsAndReleasesHotIndexName` | 实际旧宽表复现额外 ART 索引阻塞，覆盖失败、取消、重启、重试和活动日表重建 |
| @STORE-COLD21 | `ArchiveSweepIsolationTests` | 实际 DuckDB、SQLite 和 Parquet 验证单批失败、同日迟到数据延后、其他日期与域继续、合并报告多批错误、取消及重试无重复发布 |
| @STORE-COLD22 | `ArchiveWarmsColdLedgerBeforeTakingSourceWriteLease`、`ArchivePublishesOnlyItsBatchAndPreservesPreviousSnapshotAndSuppression`、`ArchiveRecoversPersistedBatchAfterCancellationBeforePublication` | SQLite 拦截计数与并发源读取验证首次加载不占写锁、单批发布、隐藏对象、全量刷新和提交后取消恢复 |
| @STORE-COLD23 | `SchemaReconcilerBackfillsBatchLookupAndInvalidatesChangedObjectKeys`、`StandardBatchLookupRecoversHistoricalRowAcrossDates`、`ManuallyRestoredNonstandardBatchKeepsHistoricalLedgerLookup` | SQLite 验证存量表缺列及索引时迁移、单一标记和模糊键、外部修改后失效，以及实际归档对跨日期与非标准历史批次的恢复 |
| @STORE-COLD24 | 保留候选索引、UTC 边界及隐藏项专项，及 S3 保留和删除重试回归 | 验证真实 SQLite 读次数、旧库补建索引、无效日期和关闭冷层的域保持可用、遗留隐藏项可恢复 |
| @STORE-COLD25 | 保留台账增量更新、同键跨域、部分取消和 SQLite 失败重试专项 | 验证对象存在性查询走非唯一索引，按行号移除已提交删除的记录并更新归档索引，保留有效快照和同键隐藏 |
| @STORE-COLD26 | 删除状态写入失败、跨重启恢复、共享引用、原端点回切及旧库升级 | 用真实 SQLite 故障注入阻断登记或提交，核对对象存在性、查询隐藏和幂等恢复；S3 由隔离端点验证归属 |
| @STORE-COLD27 | 32/33 对象边界、登记失败、结果提交失败、取消后已登记剩余对象 | 通过存储回调观察首个对象操作前的持久状态；SQLite 触发器阻断单条写入，以故障隔离及重新加载快照验证事务边界 |
| @STORE-COLD28 | `S3ReadReloadTests` 的并发清理、端点切换及取消用例 | 2026-11-29 本地和 154 专项各 71/71。真实 SQLite、AWS SDK 与隔离 HTTP 端点验证 4 组上限、组内顺序、先登记、单个索引请求失败、端点切换、取消后部分提交及重启重试 |
| @STORE-COLD29 | `ArchiveSweepIsolationTests` 的无来源变化、热表与 MQ 日表删除、历史隐藏项对账用例 | 2026-11-29 本地和 154 专项各 73/73。以读租约和 DuckDB 日表核验空轮次不取锁，验证真实删除持锁、UTC 边界保留及历史隐藏项只在发布时取锁 |
| @STORE-COLD30 | `ArchiveSweepIsolationTests.RetentionRechecksReferencesWhenLedgerReloadsDuringReconciliation` 及同键引用、取消和部分提交回归 | 2026-11-29 本地和 154 专项各 74/74。对账查询期间重载台账，核对重新查询、保留新引用及其隐藏状态 |
| @STORE-COLD31 | `ArchiveSweepIsolationTests` 的归档写入前后停顿、台账重载及提交后取消恢复 | 2026-11-29 本地和 154 专项各 76/76。以 SQLite 和真实 DuckDB 冻结表验证写入期间读者准入、切换前只读取冻结表、切换后只保留一份归档数据 |
| 四类归档、迟到补报、失败重试与重启恢复 | `ArchiveLifecycleTests.cs` + Store 全量；设置页/API 测试 | 2026-11-19：Store 153/153、Metrics 46/46，前端相关 7/7，前端构建通过；未重启部署新后端，真实 S3 四类验收待部署 |
