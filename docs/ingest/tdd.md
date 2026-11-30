# ingest — TDD

> 关联：[sdd](sdd.md) · [bdd](bdd.md) · [sop](sop.md)

| 场景 | 验证物 | 结果（日期） |
|---|---|---|
| @INGEST-HTTP-UTF8 | `OtlpHttpUtf8Tests`、`OtlpHttpBodyTests` | 2026-11-30 新增 10 例在基线和候选均通过，核对普通、gzip、替换字符、BOM 及原始事件。候选本地 Monitor 复跑 101/101，154 Linux 100 项通过并跳过 1 项 macOS 专属用例 |
| @INGEST-JSON-ATTRIBUTE-OUTPUT | `OtlpJsonAttributeOutputTests` | 2026-11-30 三项在基线和候选均通过，覆盖长短和空属性、嵌套值、原始 span 事件及 histogram 标签。本地 Monitor 91/91，154 Linux 通过 90 项并跳过 1 项 macOS 专属用例 |
| @INGEST-METRIC-LABELS | `OtlpMetricResourceLabelTests` | 2026-11-30 JSON 与 protobuf 两例在基线和候选均通过，覆盖转义、多资源、gauge/sum、histogram 及无资源标签。本地 Monitor 88/88，154 Linux 通过 87 项并跳过 1 项 macOS 专属测试 |
| @INGEST-PROTO-JSON | `OtlpProtoJsonWriterTests` | 2026-11-30 三项在基线和候选通过，核对长短和空属性、嵌套值、事件及指标标签。本地 Monitor 86/86，154 Linux 通过 85 项并跳过 1 项 macOS 专属测试 |
| @INGEST-OTLP-STREAM | `OtlpStreamingBudgetTests`、`OtlpHttpBodyTests` | 2026-11-30 基线四项复现，本地 Monitor 79/79，154 Linux 通过 78 项并跳过 macOS 专属用例。验证普通/gzip 提前拒绝、恰好达预算、读毕额度变化、无效 gzip 及 JSON/protobuf 兼容 |
| @INGEST-HTTP-BATCH | `HttpIngestBatchAdmissionTests` | 2026-11-30 基线逐项复现六例。候选本地与 154 均验证简单 JSON 和 OTLP/HTTP 拒绝时零接收，额度恢复后整批可重试 |
| @INGEST-SPAN-RESOURCE | `IngestSpanResourceTests` | 2026-11-29：定向回归覆盖原始资源和缺省资源 |
| @INGEST-S8 Go 值级映射 | `go/internal/ingest/mapper_test.go`：三信号 JSON/protobuf/gRPC 值比较、64 位整数、微秒边界、倒序时间、资源/属性/事件、全部 gauge/sum 点及 histogram | 2026-11-22：`go test -count=1 ./internal/ingest` 通过；保留 C# JSON/proto 格式差异，非整站迁移验收 |
| @INGEST-S9 Go 传输边界 | `go/internal/ingest/transport_test.go`：HTTP gzip/Content-Type/响应、坏报文、字节预算、体积上限、缺失缓冲；bufconn 三信号 gzip 与 4 MiB 拒绝 | 2026-11-22：上述 Go ingest 专项通过；HTTP 首次拒绝停止，gRPC 按信号返回拒绝数，超限不入队 |
| @INGEST-S10 Go 认证 | `go/cmd/sdata/ingest_auth_test.go`：`TestOTLPGRPCRequiresIngestCredentials` | 2026-11-22：由宿主集成任务独立执行与回填；本切片未修改认证/路由 |
| @INGEST-PF16 自身遥测降本 | `SelfTelemetryTests`、`LocalMetricExporter` 标签缓存 | 2026-11-21：SelfTelemetryTests 39/39；链路 resource JSON 静态复用，指标标签 JSON 缓存，采集策略与外部出口不变 |
| @INGEST-PF11 接入背压与字节预算 | `IngestBatchTests.SimpleJsonPreflightReturns429WithRetryAfter`、`MqPersistenceTests.ByteBudgetRejectsOversizedBatchAndTracksBufferedBytes`、OTLP/ES 背压回归 | 2026-11-21：简单 JSON 内容超预算返回 429+Retry-After；缓冲估算字节与 256 MiB 默认预算可统计；MQ持久化定向 14/14、Ingest全量 140/140。真实 1 KB/4 KB 长稳与外部压测待 PF02 |
| @INGEST-PF09 MQ 批量入缓冲回压 | `MqLogDecoderTests.EnqueueAllAsync_BufferFull_RetriesUntilAccepted`、`MqPersistenceTests.BatchEnqueuePreservesAcceptedAndDroppedCounts`、MQ 阻塞/持久化回执集 | 2026-11-21：批量拒绝记录可准确回填重试，已接受记录不重复；MQ 解码与阻塞 37/37、Store MQ 持久化 13/13。Kafka offset/RabbitMQ/Pulsar 消费者端批量确认仍待集成验收 |
| @INGEST-PF08 简单 JSON 批量入口降本 | `IngestBatchTests.SimpleJsonAllTypesReturnBatchAcceptedCounts`、`MqPersistenceTests.BatchEnqueuePreservesAcceptedAndDroppedCounts` | 2026-11-21：日志、链路、指标、遥测批量提交用例通过；批量满载计数保持逐条语义。原始 JSON 片段直传与字节预算仍待 PF11，CPU 压测待 PF02 |
| @INGEST-PF12 OTLP HTTP 请求体与事件属性降本 | `OtlpHttpBodyTests`（JSON/protobuf 普通与 gzip 请求体）、`OtlpProtoParserTests.ParseTraces_PreservesMicrosecondsAndEventAttributes` | 2026-11-21：OTLP 相关定向测试 30/30 通过；未做 OTLP CPU 压测对照 |
| @INGEST-S7 外部出口授权 | `SelfTelemetryTests`（HTTP/gRPC 独立 Header、Bearer/Basic/编码、清空覆盖环境配置、401/403及本地独立导出） | 2026-11-20：遥测39/39、此前Ingest全量116/116通过；仅本机测试接收器，无真实外发或重启部署 |
| @INGEST-AUTH1 强制鉴权与协议路由 | IngestAuthenticationIntegrationTests、IngestApiKeyFilterTests | 2026-11-19：HTTP路径与gRPC三信号鉴权11/11，Ingest全量99/99；真实外部Collector未验收 |
| @INGEST-S6 | `SelfTelemetryTests`（空/非法/不可达外部出口、本地映射/背压、真实缓冲到 DuckDB 查询） | 2026-11-19：遥测专项 23/23（含真实 DuckDB、本机 OTLP 双出口及无递归验证）；末轮宿主编译通过、Ingest 全量 96/97，鉴权用例预期放行实际 401。曾受同期 Agents 编译错误阻塞，末轮已消失；未重启部署或真实外发 |
| @INGEST-S1 | `tests/SData.Ingest.Tests/OtlpParserTests.ParseLogs_ExtractsServiceAndSeverity` | 通过（2026-11-15） |
| @INGEST-S2 | `OtlpParserTests.ParseLogs_MapsSeverityNumber` | 通过（2026-11-15） |
| @INGEST-S3 | `OtlpParserTests.ParseTraces_ExtractsSpans` + `ParseMetrics_ExtractsPoints` | 通过（2026-11-15） |
| @INGEST-S4 | `IngestBufferTests.Buffer_EnqueueDrain_CountsDropped` | 通过（2026-11-15） |
| @INGEST-S5 | 手工 curl（401 验证） | 通过（2026-11-15） |
| @INGEST-ES1 | `EsBulkParserTests.Parse_IndexAndCreate_MapsLogRecords` 等 6 例（解析/映射/坏行/配对） | 通过（2026-11-15，Ingest.Tests 17/17） |
| @INGEST-ES7 | `EsBulkParserCompatibilityTests` | 2026-11-30 三项兼容回归在基线和候选均通过，覆盖 LF/CRLF、原始文档正文、Unicode/转义、坏文档配对及无尾换行。本地 Monitor 82/82，154 Linux 通过 81 项并跳过 macOS 专属用例 |
| @INGEST-ES4 | `EsBulkBackpressureTests` | 2026-11-30 基线两项复现，本地 63/63、154 Linux 通过 62 项并跳过 macOS 专属测试。覆盖逐项顺序、背压后续项、整批 429 和单项重试 |
| @INGEST-ES6 | Filebeat 直推 e2e | e2e 待集成窗（需外部 Filebeat，见 configs/filebeat-example.yml） |
| @INGEST-G1 | `OtlpGrpcIntegrationTests.Export_ThreeServices_EnqueueRecords`（进程内 Kestrel h2c + GrpcChannel 三通道） | 通过（2026-11-15，Ingest.Tests 25/25） |
| @INGEST-G2 | `OtlpGrpcIntegrationTests.Export_BufferFull_ReportsPartialSuccess` | 通过（2026-11-15） |
| @INGEST-G3 | `OtlpGrpcIntegrationTests.BuiltinGrpcPort_ServesGrpc`（ApplyListeners 内置 4317 端口 h2c） | 通过（2026-11-15） |
| @INGEST-G4 | OTel Collector gRPC 直连 e2e | e2e 待集成窗（见 configs/otel-collector-example.yaml） |
| @INGEST-G5 | `OtlpGrpcDecodedRequestTests.Export_PreservesDecodedFieldsAndReportsRejectionsForEachSignal`（h2c + 真实接入缓冲） | 2026-11-30 本地 Monitor 83/83；154 Linux 通过 82 项，跳过 1 项 macOS 专属测试。三信号均覆盖字段和部分成功计数 |
| @INGEST-AUTH1 | `IngestApiKeyFilterTests`（三态提取 6 例 + 401/放行语义） | 通过（2026-11-15） |
| @INGEST-MQ1 | `MqLogDecoderTests`（otlp-proto/otlp-json/json/raw + json 字段映射、来源打标、RFC3339 嗅探） | 通过（2026-11-17，Ingest.Tests 64/64） |
| @INGEST-MQ2 / @INGEST-MQ11 / @INGEST-MQ13 / @INGEST-MQ15 | `MqMessageBlockingTests`（坏格式/空载荷/空结果/部分失败阻塞、原载荷重试、取消及提交前不确认） | 2026-11-20：专项17/17、Ingest全量129/129通过；旧版原文保底确认语义已废止，真实broker故障注入未执行；其余结果见 [Monitor验证](../monitor/tdd.md) |
| @INGEST-MQ18 | `MqByteCeilingTests.Consumer_ReportsTheHardLimitAndKeepsTheBrokerMessageUnconfirmed` | 2026-11-30 本地和 154 均通过。真实解码和接入缓冲验证 persist 阻塞、未确认和取消；未连接真实 broker |
| @INGEST-MQ3 | `MqLogDecoderTests.EnqueueAllAsync_BufferFull_RetriesUntilAccepted`（假缓冲前 N 次拒绝后退避重试） | 通过（2026-11-17） |
| @INGEST-MQ2 / @INGEST-MQ-SOURCE-ATTRIBUTES | `MqMessageBlockingTests` | 2026-11-30 覆盖转义的根级失败标记阻塞整条消息，可信来源覆盖、空属性及嵌套业务属性保留 |
| @INGEST-MQ-BLOCK-ISOLATION | `MqMessageBlockingTests.SuccessfulMessageLeavesAnotherMessagesBlockInPlace` | 2026-11-30 覆盖同主题成功与阻塞隔离、阻塞时间保留和取消清理 |
| @INGEST-MQ-PERSISTENCE-OLDEST | `MqRuntimeTests.PersistenceDiagnosticsAdvanceAfterTheOldestWaitEnds`、`MqRuntimeTests.LegacyPersistenceDeltaPreservesStageTimeUntilTrackedWaitsReplaceIt` | 2026-11-30 覆盖状态与采样、乱序结束、最后一条清理和既有增减计数入口 |
| @INGEST-MQ4 | 宿主启动日志：管理器「未启用实例不建连接」+ 无 broker 连接（本地烟雾验证） | 通过（2026-11-16，多实例改造后待复验） |
| @INGEST-MQ7 | 8 种解析规则样例：`MqLogDecoderTests`（log4j regex + 堆栈续行、csv 列映射、logfmt、syslog 5424/3164、json 映射、级别别名/时间格式/epoch 单测） | 通过（2026-11-17） |
| @INGEST-MQ8 | `MqConsumerManagerTests` | 2026-11-30 核对可运行过滤、稳定指纹、混合规则筛选和订阅顺序 |
| @INGEST-MQ-SHUTDOWN-BATCH | `MqRetryNotificationTests.ReconcileRestartsReadyConsumersWhileOthersAreStillStopping` | 2026-11-30 覆盖同批实例先后退出并及时重建，阻塞取消回调共享期限，超时恢复和立即重试合并 |
| @INGEST-MQ-SHUTDOWN-WAKE | `MqRetryNotificationTests.TimedOutConsumerExitWakesTheManagerAndUsesLatestConfiguration` | 2026-11-30 使用真实后台循环，覆盖超时后再次协调、完成即唤醒、按最新配置启动一次 |
| @INGEST-MQ-RETRY-CONFIG | `MqRetryNotificationTests.ImmediateRetryReadsSavedChangesBeforeTheNextReconciliation` | 2026-11-30 真实 SQLite 覆盖首次协调前、版本命中、保存启停和新增配置，以及文件回退主题变更后的重试资格 |
| @INGEST-MQ-RETRY-WAKE | `MqRetryNotificationTests.ConcurrentRetrySignalsCarryPendingWorkIntoEachNextRound` | 2026-11-30 真实后台循环覆盖协调轮次内的并发重试，以及处理完成后下一条请求再次唤醒 |
| @INGEST-MQ-RETRY-PRUNE | `MqRetryNotificationTests.ImmediateRetryCoalescesRequestsAndNeverOverlapsConsumers` | 2026-11-30 覆盖首次启动、停用再启用、并发重复重试和同一实例会话互斥 |
| @INGEST-MQ-SAVED-CONFIG | `MqRetryNotificationTests.ReconcileReusesSavedConfigurationAndRestartsOnlyTheChangedInstance` | 2026-11-30 真实 SQLite 核对版本复用、原样保存、单实例重建，以及文件回退恢复后的会话与重试资格 |
| @INGEST-MQ-FILE-FINGERPRINT | `MqRetryNotificationTests.ReconcileDetectsInPlaceFileRuleChangesWithReusableFingerprints` | 2026-11-30 核对重复协调、等长 Unicode 变更、异常后清除已移除候选实例，以及大配置扩缩 |
| @INGEST-MQ-RUNTIME-PRUNE | `MqRetryNotificationTests.ReconcilePrunesStaleRuntimeWhileAnActiveTopicIsLocked` | 2026-11-30 协调可在主题锁释放前清理孤立实例。核对活跃会话和主题更新、退出前后运行态，以及删除禁用实例后的清理 |
| @INGEST-MQ-RUNTIME-UPDATES | `MqRuntimeTests.UpdatesKeepRuleKeysAndConcurrentPersistenceWaitsIndependent` | 2026-11-30 基线及候选通过；覆盖同名不同匹配方式、区分大小写、并发累计、逆序结束和重复释放。154 真实写入器核对接收、提交回执和确认计数 |
| @INGEST-MQ-PERSISTENCE-RECEIPT | `MqRuntimeTests.PersistenceCountersWaitForReceiptAndNeverConfirmMessages` | 2026-11-30 覆盖并行写入逆序回执、记录与消息独立计数，以及失败取消保留已提交结果 |
| @INGEST-MQ-SAMPLER-SESSION | `MqConsumptionSamplerTests` | 2026-11-30 基线复现重启后继承 2 个缺口。候选覆盖同会话累计、重启清零、重试和移除规则；154 真实缓冲及 DuckDB 回读核对两个会话 |
| @INGEST-MQ-SAMPLER-DIAGNOSTICS | `MqConsumptionSamplerTests.PreservesDiagnosticAndCounterSnapshotWhenRuntimeChangesBeforeEnqueue` | 2026-11-30 基线及候选均通过。核对同名不同匹配模式、故障恢复时的快照隔离和实例通知去重；154 真实 DuckDB 回读核对故障以及重启后样本的历史 JSON |
| @INGEST-MQ-DELIVERY-SCOPE | `MqRetryNotificationTests.ReusesDeliveryContextAndReopensItAfterChannelFailure` | 2026-11-30 真实 SQLite 核对同轮上下文复用，预留异常及发送器异常后重建，并覆盖同轮停用渠道 |
| @INGEST-MQ-FAILURE-FIFO | `MqRetryNotificationTests.FailureEventsDrainOldestKeysFirstWhileMergingAtCapacity` | 2026-11-30 基线复现新主题插队，候选核对满队列接收旧键合并、拒绝新键及腾位后按首次入队顺序取出 |
| @INGEST-MQ-DELIVERY-IDLE | `MqRetryNotificationTests.IdleTickSkipsSettingsAndPendingDeliveryReadsUpdatedConfiguration` | 2026-11-30 基线空闲读取一次，候选跳过。真实 SQLite 验证配置读取异常和取消保留告警，下一轮使用更新的配置投递 |
| @INGEST-MQ-DELIVERY-QUERY | `MqRetryNotificationTests.DeliveryLookupSupportsBothSqliteModelsAndRetriesAfterCancellation` | 2026-11-30 真实 SQLite 核对两个 EF 模型、异步命令收到取消令牌、取消后无发送及下一轮继续处理 |
| @INGEST-MQ-DELIVERY-OUTCOME-BATCH | `MqRetryNotificationTests.DeliveryOutcomesBatchAfterReservationsAndNeverResendOnWriteFailure` | 2026-11-30 真实 SQLite 验证发送前可读到已提交预留、结果合批、结果保存故障回退及发送器只调用一次 |
| @INGEST-MQ-DELIVERY-SUPPRESSION-BATCH | `MqRetryNotificationTests.SuppressionBatchCommitsOnceOrFallsBackWithoutDoublingCounts` | 2026-11-30 真实 SQLite 核对正常合批、单渠道触发器失败回退和同一状态键再次出现时的计数 |
| @INGEST-MQ-DELIVERY-CAPACITY | `MqRetryNotificationTests.CapacityCountsDurableReservationsEvenWhenOneChannelFails` | 2026-11-30 真实 SQLite 验证 4096 上限、预留与结果写入错误、失败后重读及下一轮恢复；基线每个渠道重复查询容量 |
| @INGEST-MQ-DELIVERY-STATE-READ | `MqRetryNotificationTests.ChannelAndCooldownUseOneReadBeforeAnyCapacityCheck` | 2026-11-30 五种 SQLite 配置中基线均多一次读取，候选通过，核对已有冷却时的启用、禁用、缺失渠道及首次创建 |
| @INGEST-MQ-DELIVERY-RETRY | `MqRetryNotificationTests.SqliteFailureIsolatesTheChannelAndProtectsDurableReservations` | 2026-11-30 使用真实 SQLite 触发器复现基线整轮中断；候选验证预留前按渠道重试，结果写入失败显示未知，已预留的渠道保持冷却 |
| @INGEST-MQ-WRITER-INCIDENT | `MqConsumptionSamplerTests.WriterIncident*` | 2026-11-30 基线复现后到实例漏报、队列满后不重试。候选覆盖首个与后到实例、同类重试、分类变化、故障恢复和事件队列腾位。154 真实写入器复现写入失败并成功恢复 |
| @INGEST-MQ-SNAPSHOT | `MqConsumptionTests.SnapshotsAndConsumptionQueriesSurviveConcurrentInstanceChanges`、`MqRuntimeTests.WindowExpiresWithoutLosingSessionCounters` | 2026-11-30 未修改基线复现，候选本地通过 102 项，154 Linux 通过 101 项并跳过 1 项 macOS 专属用例。覆盖并发增删、快照排序、配置过滤、窗口速率与会话累计值 |
| @INGEST-MQ9 | 解析预览器：`MqLogDecoderTests.Previewer_RegexSample_ReturnsRecordsOrError`（命中 Success / 未命中 _parse_error） | 通过（2026-11-17） |
| @INGEST-MQ5 | `tool/MqProducer/verify.py`，真实 Kafka SASL | 精确/前缀消费及重启续传通过；broker 重启故障注入未执行（2026-11-18） |
| @INGEST-MQ6 | `tool/MqProducer/verify.py`，真实 RabbitMQ/Pulsar | 精确/前缀消费及服务重启续传通过；broker 故障注入未执行（2026-11-18） |
| @INGEST-MQ10 | `MqTopicMatcherTests` | 2026-11-30 基线和候选均通过，覆盖精确优先、最长前缀、同优先级按顺序、大小写及正则转义；154 用真实写入器和 DuckDB 回读精确、短前缀和最长前缀三路记录 |
| @INGEST-MQ11 | `tests/SData.Store.Tests/MqPersistenceTests.cs` | 回执、并发满载、取消 3/3；Store 全量 128/128（2026-11-18） |
| @INGEST-MQ12 | `tool/MqProducer/verify.py` | 三类精确来源均增长，新主题/队列前缀各 30/30（2026-11-18） |
| @INGEST-MQ13 / @INGEST-MQ14 | `MqRuntimeTests`（未知 JSON、并发/窗口、回执失败与取消） | 通过（2026-11-19，Ingest 73/73）；真实 broker 故障注入未执行 |
| @INGEST-MQ15 | `MqRuntimeTests.DiagnosticsPreserveFailureUntilParsingRecovers` | 通过（2026-11-19，Ingest 74/74）；真实 broker 故障注入未执行 |
| @INGEST-MQ16 / @INGEST-MQ17 | `MqRetryNotificationTests`、`MqRuntimeTests`：封顶退避、取消/稳定恢复、重复立即重试不并发、SQLite冷却跨工作器重建、发送失败/渠道停用 | 通过（2026-11-20）；本轮最终结果见 [Monitor验证](../monitor/tdd.md)，无真实通知外发或broker故障注入 |
| @INGEST-MQ-RETRY-RECOVERY | `MqRetryNotificationTests.CrossTopicFailureRestartsTheRecoveryWindowAndNewRetriesCountAgain`、`RetryHealthChecksAllTopicsAndUnrecoveredFailures` | 2026-11-30 覆盖主题健康条件、其他主题失败中断计时、满一分钟归零和新一轮不足一分钟继续退避 |
| MQ 回归 | Ingest 69/69；前端全量 189/189、消费页 5/5；tsc + vite + Linux publish | 通过；浏览器已登录并确认三类实例、精确/前缀规则、实时落库计数及凭据脱敏；全角色/双主题交互未验收（2026-11-18） |
