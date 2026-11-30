# ingest — SDD

> 关联：[bdd](bdd.md) · [tdd](tdd.md) · [sop](sop.md) · 上游：[store](../store/sdd.md) · 证据：`tests/SData.Ingest.Tests`

## 目标

低摩擦数据接入：OpenTelemetry 生态（OTLP/HTTP 双格式 + OTLP gRPC）、ES Bulk 写入兼容、简单 JSON 批量与内嵌协议，经内存缓冲进入 DuckDB，接入路径零磁盘 IO、满负荷可降级背压。

## 组件

- `IngestController`（`/api/ingest/*`）：OTLP logs/traces/metrics + 简单 JSON 批量（logs/traces/metrics/iot）。简单 JSON 日志和链路的可选 `resource` 保留原始 JSON，沿各自分区的字典写入。
- 简单 JSON 批量入口先按请求映射为四类 Store 记录，再按批调用 `IIngestBuffer` 的批量方法；简单 JSON 和 OTLP/HTTP 的批量入队预留整批条数、字节和物理通道空间。预留不足时整批拒绝并返回可重试 429。映射字典共享缓存 `JsonSerializerOptions`；原始 JSON 片段直传与字节预算属于 PF11，不在本切片改变。
- `OtlpV1Controller`（`/v1/logs|traces|metrics`，T111）：标准 OTLP/HTTP 接收器，`application/x-protobuf` 与 JSON 双格式、gzip 请求体自动解压；普通和 gzip 请求体分块核对累计解码字节，超出当前预算时停止读取并返回 429，读完后在解析前复查额度。JSON 与 protobuf 使用已解压缓冲的有效字节切片。合法 UTF-8 直接解析 JSON，非法 UTF-8 沿用字符串解码的替换字符规则；旧路径 `/ingest/otlp/v1/*` 转发同一处理链（保留一个版本周期后废弃）。
- `OtlpGrpcLogs/Traces/MetricsService`（`Ingest/Core/Grpc/`，T112）：OTLP gRPC 三服务直接使用已解码的请求对象，调用与 OTLP/HTTP protobuf 共用的 `OtlpProtoParser` 记录映射，再逐条入缓冲；缓冲满经 `partialSuccess` 上报对应信号的拒绝数（Collector 可识别）。
- `OtlpLogParser / OtlpTraceParser / OtlpMetricParser`（JSON）+ `OtlpProtoParser`（proto，static，经 `OtlpProtoParserService` 包装注入）：resource 属性提取 `service.name`、severityNumber→文本、nanos 时间戳、kvlist→JSON 字符串、histogram 派生 `.count/.sum`。
- `OtlpProtoParser` 在单批请求内复用同一个 UTF-8 JSON 写出器和字节缓冲。每份资源属性、记录属性和 span 事件先转换为独立字符串，再重置写出状态。HTTP protobuf、gRPC 和 MQ 复用这条映射路径。
- OTLP JSON 日志、链路和指标使用与 protobuf 共用的请求级 UTF-8 写出器和字节缓冲，资源和点属性写完后转为独立字符串。span 事件通过 `GetRawText()` 保留原始 JSON 文本。
- OTLP JSON 与 protobuf 的 gauge、sum 在每组资源内共用编码后的服务标签前缀及无点属性时的完整标签字符串。有点属性时与前缀组成独立 JSON。histogram 由点属性生成标签。无资源属性时，JSON 保留点标签，protobuf 数值点使用空标签对象。
- `EsBulkController` + `EsBulkParser`（`/_bulk`，T120）：NDJSON 按原请求的字符切片定位动作和文档，直接解析行切片。日志保留原始 JSON 正文，`_index` 和 `_id` 按固定字段输出元数据，update/delete 返回单项 400。部分接收返回 HTTP 200，按动作原顺序给出 201、400 和单项 429。背压且无记录入队时返回整批 429。
- `IngestApiKeyFilter`（T113 收口）：接入 key 三态提取——`X-Api-Key` 头 > `Authorization: Bearer` > `Basic`（username 任意，password=Key，Filebeat/Collector 惯例）；服务器写入强制鉴权，旧 `Ingest.RequireAuth=false` 忽略并警告；key 哈希存 SQLite `ingest_key`，有界缓存通过撤销版本立即失效。gRPC 使用 `IngestAuthenticationInterceptor`，标准 `/v1/*` 与 `/api/v1/*` 别名并存。默认开发 Key 被禁用，显式初始化 Key 不在删除后重播种。
- 宿主 `ConfigureGrpcModule`（T112）：AddGrpc + gRPC 服务注册；标准采集端口内置固化不可配置——4317=OTLP gRPC（纯 HTTP/2）、4318=OTLP HTTP、9200=ES `_bulk`（Kestrel 多端口共享同一应用路由），主端口一并显式 Listen（Kestrel 显式 Listen 时 UseUrls 失效；附加端口与主端口重叠时跳过避免重复绑定）。
- `Consumers/`（MQ 日志消费，多实例热更新，默认关闭）：`MqConsumerManagerService`（BackgroundService，每 10s 读 `GetMqInstances()`，按实例配置指纹 diff 差异化启停消费者——新增/修改/删除/停用实例自动重建对应消费者，无需重启宿主）+ 三个实例 Runner：`KafkaInstanceRunner`（Confluent.Kafka，手动批量提交 offset）、`RabbitMqInstanceRunner`（RabbitMQ.Client 7.x，手动 Ack + 自动断线恢复）、`PulsarInstanceRunner`（DotPulsar，逐条 Acknowledge）；`MqLogDecoder` 按 topic 配置的解析规则（8 种白名单，见下）分派 → `IIngestBuffer`；`MqLogPreviewer`（实现 Settings.Shared `IMqLogPreviewer`）供设置页样例试解析；本期仅日志，traces/metrics 留扩展点。
- **解析规则体系**（`MqLogFormat` 白名单，Infra.Configuration.Shared）：`otlp-proto`/`otlp-json`（OTLP 结构）、`json`（兼容 `/api/ingest/logs` 形状，或按 `MqParserOptions` 字段路径映射提取，嵌套点路径、剩余字段进 attributes）、`regex`（命名捕获组映射字段，每行匹配，未匹配续行并入上一条正文兼容堆栈）、`csv`（分隔符分列，映射字段填列索引）、`logfmt`（key=value）、`syslog`（RFC5424/RFC3164 自动识别，默认 tag→service、PRI%8→severity、msg→body）、`raw`（整条正文 + RFC3339 前缀嗅探）。公共映射层 `TextLogMapping`：时间（自定义格式串/自动嗅探/epoch，失败回退消费时间）、级别别名归一（warning→WARN、crit→ERROR、数值 0-7 syslog 表等，自定义 SeverityMap 优先）、`KeepUnmapped` 未映射字段进 attributes。

## 关键决策

- Go 对齐切片位于 `go/internal/ingest`：HTTP protobuf 和 gRPC 共用类型化 mapper，gRPC 不再序列化请求后重新解析；JSON 用类型化结构及原始标量保留 hex 标识和 64 位时间/整数，不经 float64 中转。
- C# 兼容边界显式保留：日志/指标时间截断至毫秒、span 至微秒且先分别截断起止再求差；JSON 非字符串正文/事件保持原始形状，proto 事件属性为对象；JSON 字符串 int 属性仍为字符串。proto 无 resource 的数值点 labels 为 `{}`，JSON 则保留点标签；JSON 数字 count=0 生成序列，proto count=0 不生成；JSON histogram count 必须是数字。
- Go HTTP 成功为 JSON `partialSuccess:null`（包括 protobuf 输入），背压为 429 + `Retry-After:1` + 仅 errorMessage，首次拒绝后停止；gRPC 尝试整批，仅拒绝时设置对应信号的计数。缓冲未接线或返回无效计数不伪报成功。gRPC 注册 gzip 解压，默认接收上限 4 MiB。
- Go `Protocol.CanAcceptBytes` 供宿主接入缓冲预算，在解压后、解析前检查。`MaxBodyBytes` 默认 30,000,000，同时限制线缆与解压后体积（后者是比 C# 默认宿主更严格的内存保护）；超限 413，预算不足 429，坏报文 400。宿主路由、认证和缓冲预算接线独立验收，不代表整体 Go 重写完成。

- 外部 exporter 分别使用 TraceHeaders/MetricsHeaders，统一适用于 grpc/http-protobuf；显式空字符串覆盖 SDK 环境变量 Header，避免清空后继承其它凭据。Header 的掩码与保存规则见 [settings 设计](../settings/sdd.md)。鉴权失败不影响固定本地出口。

- 自身 Trace/Metrics 固定由宿主本地 exporter 写入 `IIngestBuffer`，不走 HTTP/gRPC、无需接入凭据。外部 OTLP 仅额外导出；导出期间抑制插桩并排除 OTLP 接收路径的服务器链路，防止回环递归。指标标签平铺并带 service/instance，直方图按现有存储保存 count/sum；满载沿用缓冲丢弃计数。

1. OTLP 标准路径 `/v1/*` 与 gRPC 双通道，旧 `/api/ingest/otlp/v1/*` 保留一个版本周期（迁移期并存，见 bdd @INGEST-OT4）。
2. 分层纯化：Api 只依赖 Shared 接口（`IIngestIngestor/IIngestKeyValidator/IOtlpParser/IOtlpProtoParser/IEsBulkParser`），实现在 Core；gRPC 服务类落 Core（proto 生成物在 Core，Api→Shared 单向无法引用），命名空间 `SData.Ingest.OtlpGrpc`（避开全局 `Grpc.*` 遮蔽）。
3. 缓冲满：HTTP 返回 429 + partialSuccess 提示、gRPC 返回 partialSuccess 计数，不阻塞、不落盘。
   - PF11 字节预算：`SData:Ingest:BufferByteBudgetBytes` 默认 256 MiB，缓冲按载荷估算字节计量；简单 JSON/OTLP/ES 在预算超限时返回 429 + `Retry-After: 1`，不把拒绝记录伪报为已接收。
4. proto 选型：官方 opentelemetry-proto v1.3.2 + Grpc.Tools 编译期生成（`GrpcServices="Both"`），不引第三方 proto NuGet；生成物不提交。
5. Kestrel 明文端点 `Http1AndHttp2` 实际只服务 HTTP/1（h2c 需显式 `HttpProtocols.Http2`）——附加 grpc 端口必须纯 HTTP/2（集成测试实证）。
6. OTLP v1.3.2 形状：`ExportXxxPartialSuccess` 为顶级类型；proto 子消息默认 null 须显式 new。
  - OTLP 性能降本不改变协议形状：gzip 直接从请求流解压到最终缓冲，span event attributes 由 `Utf8JsonWriter` 原位输出，不再先生成 JSON、再 Parse/Clone。
- MQ 消费遇到 `record_too_large` 时，原消息保持未确认，监控在 persist 阶段显示阻塞。进程级预算硬上限固定，此类错误只记录一次并等待实例取消。配置变更或立即重试会重建实例；普通持久化故障仍按退避重试。

7. MQ 消费定位为**可选输入通道**（默认关闭，不建任何连接，零外部依赖承诺不变）：MQ 不做内部中间层（内部缓冲仍由 IIngestBuffer 承担），只做外部日志管道的接入面。投递语义 at-least-once：缓冲满退避重试且不确认/不提交 offset，broker 不可达按 5/10/20/40/60 秒封顶退避，之后固定 60 秒重试，不崩溃宿主。Kafka 支持 SASL（Plain/SCRAM）及 TLS 协议选择；RabbitMQ 凭据经 AMQP URI，Pulsar 管理发现支持 Bearer token（数据通道 token 尚未暴露）。MQ 等待批量事务提交后确认，失败批次保留重试；故障重投可能重复，不承诺 exactly-once。
   - PF09 批量回压切片：批量入缓冲一次尝试有界 Channel，返回被拒记录列表后只重试拒绝项；已接受记录不重复入队，原消息直到持久化回执与 broker 确认成功后才推进。
8. **多实例热更新（2026-11-17）**：配置从「每类 MQ 单实例三键」升级为 `system:mq` 实例列表（Settings 域），管理器按实例指纹（配置 JSON）diff，只重启受影响实例；旧三键未保存新配置时内存合成兼容（见 settings 模块）。实例粒度：每实例独立连接 + 自己的 topic/队列与解析规则。
9. **失败不跳过**：解析失败、空载荷、未知格式、零记录或部分记录失败均阻塞整条原消息，不写保底记录、不确认、不推进后续消费。共享处理循环持有原载荷退避重试；只有完整解析并提交后才返回给协议确认。解码器产生的失败记录仅用于预览/诊断，不能作为消费成功依据。
- 消费循环校验一次整批解码结果，直接持久化入口自行校验。带转义的候选解析失败属性按 JSON 读取。来源覆盖根级 `_mq_instance`、`_mq_rule` 和 `_mq_topic`，同条消息中没有业务属性的记录共用生成结果。

10. **主题规则（2026-11-18）**：`MatchMode=exact/prefix`（旧配置默认 exact），精确优先、其次最长前缀，同模式同名拒绝。Kafka 转义前缀后订阅正则并周期刷新元数据；RabbitMQ 经管理 API 按 vhost 发现队列名；Pulsar 经管理 API 按 tenant/namespace 发现完整主题名，运行中新主题自动纳入。实际主题写 source，实例/规则/主题写 `_mq_*` 属性。
11. 运行态经 Monitor 返回，不含凭据；消费会话以实例 ID、配置主题规则和会话 ID 隔离，60 秒固定窗口分别统计消息/记录/字节速率，解析失败、阻塞消息及确认结果分开统计。每 10 秒经统一缓冲采样到 DuckDB，历史不用于恢复在线状态；配置重建开启新会话。配置查询掩码隐藏凭据，原掩码保存保留密码。消费页分区编辑与队列配置摘要见 [settings 设计](../settings/sdd.md) 和 [UI 场景](../settings/bdd.md)，不改变消费语义。

- `MqTopicMatcher` 单次扫描选择第一条精确规则或最长命中的前缀，同长度保持配置先后顺序。生产配置列表走类型化遍历，列表扫描直接使用优化编译；通用枚举共用相同的选择规则。消费者处理原消息时解析一次规则，供接收、解码状态、落库及重试共用；独立的确认入口按配置解析。
- `MqRuntime.Snapshot` 先由并发字典拍下稳定的实例成员清单，再原地按实例 ID 排序。每个实例的主题和计数在对应实例锁内复制。每个主题在一次窗口遍历内累计最近 60 秒的消息、记录和字节速率。消费查询按配置合并这份快照，避免实例并发增删时在排序和结果构造之间读取到不同成员数。
- 消费管理器在协调锁内复用实例 ID 集合，每轮从当前配置和仍有运行句柄的实例重新填充。运行态移除时核对遍历到的条目引用，已被并发替换的条目留待下轮检查。
- 协调轮次先对需要停止的消费者发出取消，再在共享的 5 秒窗口处理完成结果。待退出任务只登记一次等待，任务与取消回调均结束后即可重建。新实例直接启动。超时撤销本轮等待并复查已完成任务，后台保留超时句柄，退出完成事件会触发协调并读取最新配置。显式协调也使用共享等待窗。
- SQLite 已保存的 MQ 配置在解析和校验成功后发布独立的期望实例集和指纹，版本未变时供协调和重试共用。文件与旧配置回退每轮重新校验，并复用协调锁内字典的容量。协调结束时，在释放锁前清空本轮条目。
- 立即重试只在当前已保存版本匹配时查询已校验的实例 ID。新保存值与文件或旧配置回退按请求重新校验，后台仍在协调时可读取完整的已发布期望集。
- 可运行判定先检查当前实例类型所需的连接参数，再找首条名称非空且格式受支持的主题。消费端用同一规则按配置顺序生成订阅列表。
- 立即重试与退出完成共用一个待处理唤醒。只有第一次发布信号，后台消费后在读取下一轮工作前清除标记，周期轮询也继续处理最新配置。
- 重试按实例 ID 合并，首次入队先登记计数再发布请求，删除请求后扣减。计数为零时跳过重试键快照和实例查找，后台按本轮配置和运行句柄清理失去目标的请求。
- 使用编译期生成的 JSON 序列化并逐字节比较完整配置，匹配时复用现有指纹，新增或变更时保存独立副本。UTF-8 写入缓冲由协调锁保护，每轮结束清空，并跨轮保留最多 64 KiB 的容量。
- `MqRuntime` 以区分大小写的（规则名，匹配方式）为键，通过静态委托在实例锁内更新计数。并发写入等待和阻塞诊断均直接遍历时间值取最早项。
- `MqConsumptionSampler` 按实例 ID 升序，在实例锁内只复制历史字段和诊断；通过窗口内是否有消息判断消费状态。历史与 Monitor 共用状态和诊断计算，保留诊断 JSON 字段及失败顺序。诊断使用编译期生成的 JSON 序列化器。序列化、写入器故障通知及入队在实例锁外。
- 采样器通过专用缓冲方法读取共享写入器故障。一次连续同类故障中，采样器按实例通知；只在事件入队成功后记录通知，后续进入待落库的实例也能收到。
- `MqConsumptionSampler` 每轮共用采样时间。正常样本直接尝试入队；有积压时清理已移除规则、更新累积值并重试。采样缺口只累计在同一实例、主题规则、匹配模式及会话内。
- 阶段诊断分别保留连接、解析、持久化、确认的最近失败及恢复时间；解析原因使用安全分类和 JSON 行列位置，不返回载荷。阻塞状态按原消息关联，记录阻塞数量与最早阻塞时间；持久化等待记录最早在途时间。
- 单条消息收到提交回执后，在同一实例锁内移除等待、增加已落库记录和一条待确认消息，并共用回执时间。失败或取消清理该消息的等待。
- 持久化等待变更时更新计数并清除最早时间缓存。状态快照和历史采样在实例锁内按需计算并共用最早起始时间。
- 在原消息首次阻塞时生成标识，同一消息的解析及写入重试共用标识，取消或恢复时按该标识清理。

- 未恢复失败优先于消费状态；已恢复诊断只留历史。`MqRetry` 初始/封顶间隔可配置，稳定正常进展一分钟后重置；管理员立即重试由管理器串行重建整个实例，旧任务未退出不启动新任务。坏格式会持续阻塞重试，需修复解析规则或生产端数据；不提供自动忽略或推进。
- 仅当实例有尚未重置的退避次数，成功确认才检查各主题的健康状态。主题的连接及故障检查结果在实例锁内缓存，连接状态改变或故障恢复后重新计算，新故障立即标记为不健康。退避次数归零后的确认直接返回，下一次退避重新开始健康计时。
- 冷却内抑制更新和已执行发送的结果共享最多 32 条的写回批次。处理下一条前检查同一状态键、批量上限和调度周期，必要时先提交。实际发送前单独持久化冷却预留。批次事务回滚后，抑制任务逐渠道重新处理，已发送任务只尝试写回结果；无法保存的结果显示为未知。
- 通知渠道启用状态和当前冷却记录在同一条 SQLite 查询中读取。查询按 EF Core 模型复用编译结果，每次传入实例、主题、渠道及取消令牌，并读取当前数据。已有记录直接更新。串行工作器首次建记录时读取剩余容量，同轮复用，提交后扣减。创建失败使容量失效，下次创建前重读；每轮独立核对。
- 同一轮投递和状态写回复用一个按需创建的 EF Core 工作范围；每次成功处理后清除跟踪实体，异常后释放并重建。渠道启用状态仍按任务读取。
- 通知工作器按渠道处理，每轮对未持久处理的失败任务最多尝试一次。积压达到一批时暂停接收新的事件，保留原有合并队列。冷却成功持久化后退出重试范围，投递结果落库报错按未知显示。数据库忙或锁定时结束当前轮，后续轮继续未处理任务。
- 告警事件按实例和实际主题合并。新键按首次入队顺序取出，现有键累计次数并更新故障详情，保留等待顺序。达到容量时仍接收现有键的更新，并拒绝新键。
- 轮询只在有事件或待重试渠道时读取最新 MQ 配置。先读取配置再取出事件，读取失败时事件保留在合并队列。
- 消费通知默认关闭，复用 Settings.Shared Sender；按实例＋实际主题＋渠道预留 SQLite 冷却窗口（默认十分钟），窗口内失败合并计数，下一次允许通知带汇总。发送失败也占预算，不立即重发；通知事件最多2048个、冷却记录最多4096条，达到上限抑制，不阻塞消费。恢复通知本期不发送。

## 已知问题

- OTel Collector / Filebeat / MinIO / Grafana / MQTTX e2e 均待集成窗（T900 统一补验）。
- OTLP/HTTP 仅鉴权到接入 Key（无 per-tenant 隔离）；内网单机定位下可接受。
