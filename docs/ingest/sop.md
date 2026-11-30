# ingest — SOP

> 关联：[sdd](sdd.md) · [bdd](bdd.md) · [tdd](tdd.md)

## 接入配置

| 协议 | 端点 | 认证 |
|---|---|---|
| OTLP/HTTP（标准+旧路径） | `POST /v1/{logs,traces,metrics}` 与 `/api/ingest/otlp/v1/*` | 三态：`X-Api-Key` / `Bearer` / `Basic`(password=Key) |
| OTLP gRPC | gRPC 服务（内置 4317 标准端口，纯 HTTP/2；主端口仅 HTTP/1） | 同上（metadata 头） |
| ES Bulk | `POST /_bulk` | 同上（Filebeat Basic） |
| 简单 JSON 批量 | `POST /api/ingest/{logs,traces,metrics,iot}` | 同上 |
| Kafka 日志消费 | 配置驱动：多实例（日志消费页 `system:mq` 或文件 `SData:Mq:Instances`；旧三键 `SData:Kafka` 兼容合成），每实例 `{BootstrapServers,GroupId,Topics:[{Name,Format,Parser}]}` | `SecurityProtocol/SaslMechanism/SaslUsername/SaslPassword`；生产优先 SaslSsl |
| RabbitMQ 日志消费 | 同上，实例 `{Uri,Topics:[…]}`；prefix 需管理 API 和 vhost 权限 | AMQP Uri 内置凭据 |
| Pulsar 日志消费 | 同上，实例 `{ServiceUrl,SubscriptionName,Topics:[…]}` | broker 侧直连（token 暂未暴露） |

- OTel Collector 对接清单见 [configs/otel-collector-example.yaml](../../configs/otel-collector-example.yaml)；Filebeat 见 configs/filebeat-example.yml。
- OTLP/HTTP JSON 与 protobuf 均可使用 `Content-Encoding: gzip`；C# 接收端按分块读取的解压后累计大小检查预算，超预算返回 429 和 Retry-After。压缩请求排查应核对解码后大小与当时的接入预算。高吞吐排查时先确认缓冲 writer 日志与 /metrics，再以相同压缩方式比较客户端 CPU 和吞吐，不要仅凭压缩后字节数估算服务端解析成本。
- Go ingest 专项回归：在 `go` 目录执行 `go test -count=1 ./internal/ingest`，不依赖 DuckDB/CGO。宿主认证另跑 `go test ./cmd/sdata -run TestOTLPGRPCRequiresIngestCredentials`（宿主测试按部署工具链配置 DuckDB）。
- Go 宿主应为 `Protocol.CanAcceptBytes` 接线真实缓冲预算；`MaxBodyBytes` 默认 30 MB，压缩前后均受限，超过返回 413（比 C# 默认解压后边界更严格），预算拒绝返回 429。gRPC 默认 4 MiB 且支持 gzip；拆分大批次，不通过压缩绕过限制。HTTP 成功即使是 protobuf 请求也返回 JSON；gRPC 成功不带 partialSuccess。
- Key 在系统设置 API & Agents 管理，管理员可显式查看 Key（旧哈希记录需先重置）；重置、停用、删除对后续请求立即生效，查看与密钥环备份要求见 [设置运维](../settings/sop.md)。服务器 HTTP/gRPC 强制鉴权，RequireAuth=false 不再生效。升级会禁用已知默认开发 Key；已有自定义 Key 保留。InitialApiKey 仅显式首次初始化，撤销后重启不会恢复。生产使用 TLS；浏览器 RUM 不携带此秘密。
- MQ 多实例（日志消费页 `/log-consumption`，保存后 10s 内自动热更新，无需重启）：每实例独立连接与 topic 列表；每 topic 解析规则 8 种——`otlp-proto`（collector Kafka exporter 默认）/ `otlp-json` / `json`（兼容 /api/ingest/logs 形状或配字段映射）/ `regex`（命名捕获组，如 log4j/nginx 行）/ `csv`（分隔符+列索引）/ `logfmt`（key=value）/ `syslog`（RFC5424/RFC3164）/ `raw`（纯文本行）。解析规则可在页面「测试解析」粘样例试跑（不落库）。
- 消费异常默认按5/10/20/40/60秒退避，封顶后固定60秒重试；初始/最大间隔可在实例编辑中调整。Status 显示下次重试和倒计时；立即重试会重建整个实例，需确认，不会重放已确认消息。坏格式保持原消息阻塞重试，不确认、不推进；修复规则保存后热更新并重新处理未确认消息。
- 实例持续健康推进满一分钟后，下一次故障从初始间隔重试。核对未恢复的主题故障时，检查同一实例下的其他主题。
- 消费通知默认关闭，选择系统已启用渠道后才发送；默认每队列/渠道十分钟最多一次，窗口内合并计数。发送失败也占窗口，下一次新失败可携带上个窗口汇总；冷却记录存SQLite，重启不清零。恢复通知本期不发送。Status 可查看投递结果、冷却截止及抑制次数。
- Status 按实例和配置主题汇总，前缀不展开实际队列；最近 60 秒速度不是 broker lag。解析失败与确认失败独立显示，落库成功不代表确认成功；失败不以原文落库替代消费成功。
- Status 展开「最近失败」核对阶段、失败时间和安全原因；同时核对阻塞消息数、阻塞时长和下次重试时间。等待超过 30 秒仅提示排查，不断言已失败；共享 writer 失败摘要用于定位下游重试。
- 解析失败、空载荷、零记录及部分失败均不确认、不写入保底记录，保持阻塞直到原消息成功。使用「测试解析」排查规则并修正保存；持续无效的消息将持续阻塞。当前Kafka按实例串行消费，RabbitMQ共享通道也可能影响同实例其他队列；Pulsar按实际主题循环。broker保留期/TTL仍由部署保证。

## 常见问题

| 现象 | 处置 |
|---|---|
| 401 | 缺失、错误、停用或已撤销的接入 Key；服务器推送始终要求凭据 |
| 429 partialSuccess | 缓冲满：调大 `Ingest:BufferCapacity`，检查落库是否受阻（看 writer 日志） |
| 429 且 Retry-After | 字节预算或条数预算超限：先检查 `SData:Ingest:BufferByteBudgetBytes`（默认 256 MiB）与 `BufferCapacity`，确认缓冲落库恢复后再重试，不删除 WAL |
| ES Bulk 返回 200 且 `errors: true` | 按 `items` 原顺序核对状态。201 已入队，400 需修正请求，单项 429 稍后单独重试。顶层 429 携带 `Retry-After: 1`，可重试整条请求。 |
| ES Bulk 解析开销 | 对照相同批大小、文档大小与换行格式的样本，分别记录解析分配和 HTTP 完整请求耗时。坏文档和单项背压可用固定动作顺序的回归核对。 |
| C# OTLP protobuf 映射开销 | 使用同批大小和相同属性、事件的 protobuf 样本，对照已解码请求的处理器分配和完整 RPC 往返。资源、记录、事件和指标标签用长短交替样本核对字段。 |
| OTLP HTTP JSON 编码与读体 | 比较时固定明文或 gzip 方式并记录解压后长度。前导 BOM 或错误的 JSON 结构返回 400，字符串内非法 UTF-8 沿用替换字符规则。 |
| OTLP JSON 属性写出开销 | 用相同点数、属性数量和嵌套形状对照每批托管分配。验证属性长短交替、多资源切换及 span 事件原文。 |
| OTLP 指标标签或映射开销 | 用相同 gauge、sum 点数及点属性比例比较 JSON 与 protobuf 请求。按资源核对带点属性、仅服务名和无资源三种标签形状，另查 histogram 的 count/sum。 |
| OTLP 请求 400 | 检查 JSON/AnyValue 形状、数值枚举与 Content-Type；protobuf 用 application/x-protobuf，gzip 内容须完整；JSON histogram count 使用数字 |
| C# OTLP gRPC 成功但存在拒绝计数 | 按信号读取 `partialSuccess` 的拒绝计数，核对缓冲条数和字节预算及 writer 写入。性能对照固定三信号批大小，分别记录处理器开销和进程内 h2c 往返；DuckDB 落库独立验收。 |
| Go OTLP 请求 413 / gRPC ResourceExhausted | 请求超过体积上限，减小批次；压缩请求按解压后大小检查，不能依靠高压缩比绕过 |
| 数据延迟可见 | 缓冲批量 ~200ms 落库属正常 |
| 简单 JSON 或 OTLP/HTTP 整批 429 | 本批零入队，可按 Retry-After 重试。请求条数或估算字节数超过空缓冲可提供的额度时，按发送端的批量设置拆分。 |
| MQ 投递结果批次写入失败 | 查看逐渠道结果落库和 SQLite 错误。成功预留的冷却窗口继续生效，结果写入重试只更新状态。 |
| MQ 抑制计数批次写入失败 | 对照工作器告警日志与渠道抑制计数；批次回滚后逐渠道回退，单独失败的任务留给后续轮次。 |
| MQ 告警状态容量已满 | 检查 SQLite 告警状态总数及预留写入日志。达到 4096 时抑制新状态，已提交的预留即占用容量。 |
| MQ 告警事件持续积压 | 按首次入队顺序处理已接收的主题。等待队列满 2048 个实例和主题组合时拒绝新组合，已排队的组合仍累计失败次数。 |
| MQ 告警配置读取异常 | 检查系统设置读取日志。告警仍在合并队列，工作器后续轮次重新读取配置后继续投递。 |
| MQ 告警渠道状态为停用 | 核对系统通知渠道是否启用或已删除，并查看该实例和主题的冷却记录。同轮停用的渠道按处理当时的配置判断。 |
| MQ 告警渠道查询被取消 | 同一工作器下一轮继续查询尚未预留的渠道。复验时在 SQLite 异步命令执行前取消本轮，核对下一轮调用一次发送器并写回冷却状态。 |
| MQ 告警投递结果未知 | 检查 SQLite 写入和通知日志。成功预留的冷却窗口仍有效；预留前失败的渠道在工作器恢复后重试。 |
| MQ 共享写入器故障持续重试 | 对照状态页显示的最新失败时间和实例待落库数量。同类故障持续期间每实例至多入队一次，随后才受影响的实例在后续采样通知。 |
| MQ 规则归属异常 | 先核对是否存在精确规则，再比较匹配前缀长度。结合落库日志的 `_mq_rule`（配置规则）和 `_mq_topic`（实际来源）核对。 |
| MQ 消费运行态计数异常 | 对照规则名与匹配方式。提交回执结束对应写入等待，已落库按记录数增加，待确认按消息数增加。协议确认成功后才进入已确认。 |
| MQ 持久化阶段起始时间变化 | 对照仍在等待的最早消息。较晚消息先结束时保留原起始时间，最早消息结束后以剩余等待为准。 |
| MQ 同一主题仍显示有阻塞消息 | 对照阻塞数量与最早阻塞时间。其他消息可能已经提交，失败消息在恢复或取消后清理自己的阻塞状态。 |
| MQ 日志来源属性异常 | 核对日志根级的 `_mq_instance`、`_mq_rule` 和 `_mq_topic`，分别对应实例、配置规则和实际主题。 |
| MQ 消费采样出现会话切换 | 按 `sessionId` 解读 `samplingGaps`。同一会话合并积压样本会增加缺口，新会话的首个样本从零累计。 |
| MQ 配置切换时的状态查询 | 同时增删测试实例与读取消费状态，核对快照 ID 严格升序、固定实例会话、配置过滤和禁用状态。同时核对历史采样与消费状态查询的会话、规则、状态及故障诊断。 |
| MQ 消费未启动 | 实例 `Enabled=true` 且连接串与 Topics/Queues 非空；管理器日志有「MQ 消费者已启动/已停止」记录；实例被过滤（禁用/缺连接/无有效 topic）则不出现在期望集 |
| MQ 已删除实例的运行态仍在 | 核对消费者是否已退出。尚有运行句柄的实例继续保留，退出后协调时清理。删除禁用实例后，下一轮协调清理其运行态。 |
| MQ 消费者尚未退出 | 按日志实例 ID 检查旧消费者及其取消回调。同批退出共享 5 秒等待窗口，各实例完成后即可重建。超时后保留句柄，旧消费者退出会触发一轮协调，按当时的配置清理或启动。 |
| MQ 保存配置后会话变化 | 对照被修改实例的主题规则和运行会话 ID。同一份配置重复保存时应保留会话，解析规则变化时受影响实例应重新建立会话。 |
| MQ 立即重试被拒绝 | 检查当前配置中实例是否存在、已启用，连接参数是否与实例类型匹配，并至少有一条名称非空且格式受支持的主题。 |
| MQ 从文件回退恢复到已保存配置 | 确认协调后运行实例与已保存配置一致，重试接受已保存配置中的可运行实例。 |
| MQ 同时收到多条立即重试 | 请求按实例合并，并共享一次待处理的唤醒。核对目标是否仍有运行中的消费者，首启和重新启用各建立一次会话。 |
| MQ 文件配置修改后会话变化 | 核对修改前后的实例 ID、主题解析规则与运行会话 ID。规则变化时受影响的实例建立新会话。若日志显示本轮配置读取失败，检查配置并在修正后回读会话。 |
| MQ 配置改了没生效 | 多实例热更新检测周期 10s；确认保存成功（PUT /settings/mq-instances 200）且实例指纹变化（改的是已启用实例）；旧单实例键在保存过 system:mq 后不再读取 |
| 解析结果字段不对 | 日志消费页该 topic「测试解析」试跑样例；检查字段映射/时间格式/级别别名；失败行按 `_parse_error` 标记过滤 |
| MQ 消费暂停/滞后 | 缓冲满退避重试（日志「接入缓冲已满」）：调大 `Ingest:BufferCapacity` 或排查落库阻塞；恢复后自动续消费不丢（at-least-once） |
| MQ 持久化阻塞显示 `record_too_large` | 查看消费者日志记录的单条估算和预算硬上限，核对积压消息的可解析大小及字段映射。消息未确认，修正后通过日志消费页「立即重试实例」重新处理。内存配额改变后需重启服务以重算硬上限。 |
| MQ 批量入队重复计数 | 正常批量入队只统计本批 accepted/dropped；只有被拒记录进入退避重试，不对已接受记录重复入队 |

## 验收流程

- 验证简单 JSON 链路时，用携带 `resource` 的 span 接入，随后在链路结果中核对资源内容；缺省字段的 span 也应正常落库。

- 外部 OTLP 401/403 时检查对应信号 Header、协议和接收端权限；不要关闭本地采集。Header 配置、保留与清空见 [settings 运维](../settings/sop.md)，不会转发给内部接收器。

- 自身链路和指标固定写入本机，不配置外部 OTLP 也会采集。检查 service=sdata，等待链路批次约 5 秒、指标约 60 秒及缓冲落库；外部地址清空仅停外部出口。容量满时仍按缓冲策略丢弃，不承诺零丢失。专项验证见 `SelfTelemetryTests`。

1. `dotnet test tests/SData.Ingest.Tests` 全绿。
2. curl 接入样例 → `/api/logs` 可查询。
3. MQ 真实环境、限速造数、主题规则、停启命令和验收脚本见 [MqProducer](../../tool/MqProducer/README.md)。前缀匹配区分大小写；Pulsar 使用完整主题名前缀。RabbitMQ 消费已有队列，不自动声明（避免与既有队列参数冲突）。
4. MQ 等待事务提交再确认，失败批次重试；取消时不确认，重投允许重复。持续落库失败会阻塞后续批次，先修复 writer 错误，不要通过扩大缓冲掩盖故障。
