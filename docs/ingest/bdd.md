# ingest — BDD

> 关联：[sdd](sdd.md) · [tdd](tdd.md) · [sop](sop.md)

Feature: 数据接入

  @INGEST-S8 @auto:e2e
  Scenario: Go 接入保留遥测内容与时间精度
    Given 遥测包含服务资源、属性、事件、关联标识及大整数时间
    When 通过文本或二进制格式提交日志、链路和指标
    Then 日志与指标时间按毫秒保存，链路时间和时长按微秒保存且倒序时长为零
    Then 全部有值指标点含零值被保留，直方图按既有格式规则生成计数与总和序列

  @INGEST-S9 @auto:e2e
  Scenario: Go 接入保持各传输的反馈与有界读取
    Given 接入内容可以压缩且缓冲有容量限制
    When 提交合法、损坏、超大或被缓冲拒绝的内容
    Then 成功不携带拒绝信息，失败不得伪报成功，拒绝反馈遵循各传输既有规则
    Then 解压内容参与字节预算，超大内容不会进入缓冲

  @INGEST-S10 @auto:e2e
  Scenario: Go 遥测入口要求有效接入凭据
    Given 服务提供文本与远程调用两类遥测入口
    When 客户端省略凭据、重复提交凭据或携带无效凭据
    Then 接入被拒绝且不会写入缓冲

  @INGEST-PF11 @auto:xunit
  Scenario: 接入字节预算超限返回背压
    Given 接入缓冲字节预算为 256 MiB
    When 简单 JSON、OTLP 或 ES Bulk 请求在估算字节或解析前超出可用预算
    Then 请求返回 HTTP 429、携带 Retry-After 且不入队或只计整批丢弃，不伪报已接收

  @INGEST-PF13 @auto:xunit
  Scenario: 缓冲满载时接入请求在反序列化前被快速拒绝
    Given 接入缓冲条数接近容量上限或字节预算已耗尽
    When 简单 JSON 接入请求在模型绑定（请求体反序列化）之前到达
    Then 请求立即返回 HTTP 429 与 Retry-After，响应 accepted 为 0 表示整批未解析未接收，客户端需整批重试
    Then 被拒请求不产生请求体反序列化开销，快速拒绝次数计入 sdata_ingest_fast_rejected_total

  @INGEST-PF14 @auto:xunit
  Scenario: OTLP 解析结果按批入缓冲
    Given 一个 OTLP 请求解析出多条日志、链路或指标记录
    When 解析结果提交到接入缓冲
    Then 三类记录按批提交并返回接受与丢弃条数，部分拒绝时响应仍为 429 并在 partialSuccess 提示

  @INGEST-PF15 @auto:xunit
  Scenario: OTLP 端点在缓冲满载时于读体前快速拒绝
    Given /v1 与 /ingest/otlp 各端点挂载接入背压过滤器
    When 接入缓冲接近容量上限或字节预算耗尽时 OTLP 请求到达
    Then 请求在读体与解压之前立即返回 HTTP 429 与 Retry-After，不再产生解压与解析开销

  @INGEST-PF16 @auto:xunit
  Scenario: OTLP proto 解析在请求内复用 JSON 写出缓冲
    Given 一个 OTLP proto 请求解析出多条记录
    When 属性、事件与 resource 转为 JSON 字符串
    Then 同一请求共用一个写出缓冲逐条复用，trace/span id 以查表直写小写 hex，输出形状与既有契约一致

  @INGEST-HTTP-BATCH @auto:xunit
  Scenario: 简单 JSON 和 OTLP HTTP 的整批重试不重复入队
    Given 批大小达到或超过缓冲条数限制、字节不足或物理通道被 MQ 占用
    When 提交无法整批放入的请求
    Then HTTP 429 与 Retry-After 表示本批零入队，余量足够后可重试原批

  @INGEST-PF17 @auto:config
  Scenario: 链路热表 trace_id 索引可按配置省略
    Given 配置 Ingest:TraceIndexEnabled
    When 创建 traces 天表
    Then 开启时建表附带 trace_id 索引，关闭时省略索引以提升写入吞吐（等值查询由列存扫描承担）

  @INGEST-PF09 @auto:xunit
  Scenario: MQ 批量入缓冲只重试被拒记录
    Given MQ 消息批量解析为日志记录且接入缓冲容量不足
    When 第一批提交发生部分拒绝
    Then 已接受记录不重复入队，仅被拒记录退避重试后进入缓冲，原消息仍保持未确认直至持久化回执完成

  @INGEST-MQ18 @auto:xunit
  Scenario: 超过预算硬上限的 MQ 消息保持未确认
    Given 已接收消息解码出超过接入预算硬上限的单条日志
    When 持久化在准入前返回字节超限
    Then 消费进入 persist 阻塞并记录 record_too_large，保持未确认，实例取消时退出等待

  @INGEST-PF08 @auto:xunit
  Scenario: 简单 JSON 批量按批入缓冲
    Given 接入请求包含日志、链路、指标或遥测记录
    When 提交批量简单 JSON
    Then 四类记录经单次批量缓冲提交并返回各自接受数与丢弃数，缓冲满仍逐条计数丢弃

  @INGEST-SPAN-RESOURCE @auto:xunit
  Scenario: 简单 JSON 链路记录保留资源
    Given 批量链路中同时有携带资源及未携带资源的记录
    When 提交简单 JSON 链路记录
    Then 携带资源的记录可查回原始资源，未携带资源的记录正常接收

  @INGEST-PF12 @auto:xunit
  Scenario: OTLP HTTP 压缩与非压缩请求保持一致解析
    Given OTLP/HTTP 接收 JSON 或 protobuf 请求体
    When 请求体为普通内容或 gzip 内容
    Then 请求体只经一条读取/解压路径，解析结果相同，span event 属性直接写入 JSON 输出

  @INGEST-OTLP-STREAM @auto:xunit
  Scenario: HTTP 请求体超出字节额度时停止读取
    Given 标准或旧 OTLP/HTTP 入口收到普通请求体或 gzip 请求体
    When 已读或已解压的累计字节超出当前接入预算
    Then 停止应用层读取，返回 429 和 Retry-After，整批不解析、不入队
    And 恰好在预算内的请求可继续解析；读完时额度变小则在解析前拒绝

  @INGEST-MQ16 @auto:xunit
  Scenario: 消费失败自动退避并支持立即重试
    Given 消费实例出现未恢复失败
    When 自动重试或管理员重复请求立即重试
    Then 失败优先显示且重试间隔逐步增加至固定上限，同一实例不会并行运行多个消费者

  @INGEST-MQ-RETRY-RECOVERY @auto:xunit
  Scenario: 实例恢复后重新开始新一轮退避
    Given 消费实例已经退避且一个主题的确认仍失败
    When 另一主题确认成功，随后实例连续健康推进满一分钟
    Then 未恢复失败中断健康计时，之后的新故障从初始间隔开始退避
    And 新一轮健康推进不足一分钟时，下一次失败继续增加退避间隔

  @INGEST-MQ17 @auto:xunit
  Scenario: 队列失败通知按窗口抑制
    Given 消费实例启用通知且选择有效渠道
    When 同一队列在窗口内反复出现不同阶段的失败并重建消费者
    Then 同一渠道只投递一次且其余失败计入抑制，窗口过后新的失败携带汇总信息，停用渠道不能发送

  @INGEST-S7 @auto:xunit
  Scenario: 外部遥测携带独立授权且拒绝不影响本机
    Given 链路和指标出口配置了不同授权
    When 外部目标接收遥测或拒绝授权
    Then 各出口携带自己的授权，本机链路和指标仍正常写入且无递归

  @INGEST-S6 @auto:xunit
  Scenario: 自身遥测不依赖外部目标
    Given 未配置外部遥测目标或外部目标不可用
    When 服务产生自身链路和指标
    Then 数据仍进入本机缓冲，满载时按既有策略计数丢弃且不产生递归链路

  @INGEST-S1 @auto:xunit
  Scenario: OTLP 日志解析出服务名与级别
    When 提交包含 resource.service.name=order-service 与 severityText=WARN 的 OTLP logs JSON
    Then 解析结果的服务名为 order-service、级别为 WARN、正文与 traceId 正确

  @INGEST-S2 @auto:xunit
  Scenario: severityNumber 映射级别
    When 提交 severityNumber=17 且无 severityText 的日志
    Then 解析级别为 ERROR

  @INGEST-S3 @auto:xunit
  Scenario: OTLP 链路与指标解析
    When 提交 resourceSpans（kind=2, status.code=2）与 gauge/histogram metrics
    Then span 的 kind=server、status=error、时长 5ms
    Then 指标生成 cpu/mem 及 latency.count/latency.sum 序列

  @INGEST-S4 @auto:xunit
  Scenario: 缓冲满负荷丢弃并计数
    Given 缓冲容量 2
    When 连续写入 3 条日志
    Then 第 3 条被丢弃且统计 dropped=1

  @INGEST-S5 @manual
  Scenario: 错误 key 接入被拒
    When 携带无效 X-Api-Key 调用 /api/ingest/iot
    Then 返回 401

  @INGEST-ES1 @auto:xunit
  Scenario: ES Bulk index/create 批量写入日志
    When 提交 NDJSON（index 与 create 动作混排）到 /_bulk
    Then 每条文档解析为日志记录：_index 映射服务名与来源属性、@timestamp/log.level/trace.id 正确
    Then 响应为 ES 形状 {took, errors:false, items:[{index:{status:201}}]}

  @INGEST-ES7 @auto:xunit
  Scenario: ES Bulk 按行切片时保留配对和文档正文
    Given NDJSON 使用 LF 或 CRLF，包含空行、转义字符或无尾换行
    When 按原始请求的字符切片解析动作行与文档行
    Then 保留动作顺序、索引和文档 ID，入队日志保留 JSON 正文，失败项仍能定位

  @INGEST-ES2 @auto:xunit
  Scenario: update/delete 返回 ES 形状错误项
    When NDJSON 含 update（带 doc 行）与 delete（无文档行）动作
    Then 对应项返回 {status:400, error:{type:"illegal_argument_exception"}} 且后续行配对不错位

  @INGEST-ES3 @auto:xunit
  Scenario: 坏行单项失败不影响其余项
    Given NDJSON 中一条文档行为非法 JSON
    Then 该项失败 parse_exception、errors:true，其余项正常入库

  @INGEST-ES4 @auto:xunit
  Scenario: ES Bulk 根据实际入队结果返回背压
    Given ES Bulk 批次中的有效记录有部分能入队或者全部被缓冲拒绝
    When 接入接口响应，客户端按返回的状态重试
    Then 部分接收返回 HTTP 200，并按原顺序标记已接收 201、解析错误 400、缓冲拒绝 429
    And 零接收且存在背压时返回整批 HTTP 429 与 Retry-After: 1

  @INGEST-ES5 @manual
  Scenario: Filebeat 直推鉴权
    When Filebeat 以 Basic（password=接入 Key）或 X-Api-Key 推送 /_bulk
    Then 鉴权通过并入库（9200 标准端口内置固化，见 T112）

  @INGEST-ES6 @manual @e2e-待集成窗
  Scenario: Filebeat 直推端到端
    Given SData 内置 9200 标准端口与接入 Key
    When Filebeat 按 configs/filebeat-example.yml 直推 /_bulk
    Then 日志按 _index 落 logs.source 并可查询；Filebeat 根据整批或逐项 429 重试相应事件（集成窗补验）

  @INGEST-OT1 @auto:xunit
  Scenario: OTLP/HTTP(proto) logs 报文解析入库
    When 提交 application/x-protobuf 的 ExportLogsServiceRequest（含 gzip 请求体）
    Then 解析出服务名 order-service、severity=WARN、正文与 trace/span 关联（hex 形态与 JSON 路径一致）且属性/资源 JSON 保真

  @INGEST-OT2 @auto:xunit
  Scenario: OTLP proto traces 与 metrics 解析语义对齐 JSON 路径
    When 提交 proto 报文（span kind=Server/status=Error/时长 5ms；gauge 与 histogram metrics）
    Then span 映射 server/error/5000us；指标生成 cpu.usage(gauge) 与 latency.count/latency.sum(histogram) 序列且标签含 service

  @INGEST-OT3 @auto:xunit
  Scenario: 非法 proto 报文拒绝
    When 提交非 proto 字节到 /v1/logs
    Then 返回 400 且错误消息中文（InvalidProtocolBufferException/JSON 异常/解压异常统一捕获）

  @INGEST-PROTO-JSON @auto:xunit
  Scenario: 在单批 protobuf 映射中连续写出独立 JSON 文档
    Given 一批 OTLP protobuf 包含不同资源，以及长、短、空属性和 span 事件
    When 依次映射日志、链路和指标的请求
    Then 每条资源、属性、事件或标签使用各自完整的 JSON 字符串，保留空值及 histogram 的 count 和 sum 标签

  @INGEST-HTTP-UTF8 @auto:xunit
  Scenario: OTLP HTTP 在请求字节中解析 JSON 并保留编码行为
    Given 标准和旧路径收到普通或 gzip JSON 请求
    When 接入日志、链路或指标
    Then 多字节字段和 span 事件原文按现有规则映射，非法 UTF-8 字符串按原规则替换字符
    And 带前导 BOM 或结构不合法的 JSON 返回 400

  @INGEST-JSON-ATTRIBUTE-OUTPUT @auto:xunit
  Scenario: 同一 OTLP JSON 批次独立写出每份属性对象
    Given 批次内连续出现长短属性、空属性和嵌套属性
    When 映射三种信号，复用本批属性的 JSON 写出器和缓冲
    Then 每条记录只包含自身的属性文本，保留嵌套值与空值语义
    And span 事件保留请求中的原始文本

  @INGEST-METRIC-LABELS @auto:xunit
  Scenario: 同一资源的指标点保留各自标签
    Given OTLP JSON 和 protobuf 批次包含多个资源组、带或不带点属性的 gauge 和 sum，以及 histogram
    When 映射为接入指标记录
    Then 每个数值点使用所在资源的服务名并保留转义，histogram 派生记录使用各自的点标签
    And 无资源属性的 JSON 保留点标签，protobuf 数值点使用空标签对象

  @INGEST-OT4 @manual
  Scenario: 标准路径与旧路径并存
    When OTel Collector 推送 /v1/logs|traces|metrics 或旧 /ingest/otlp/v1/*（转发同一处理链）
    Then 双格式（x-protobuf/JSON）与 gzip 均可入库，鉴权沿用 X-Api-Key/Bearer（旧路径保留一个版本周期后废弃，见 T113 收口）

  @INGEST-G1 @auto:xunit
  Scenario: OTLP gRPC 三通道推送入库（T112）
    When OTel Collector 经 gRPC（LogsService/TraceService/MetricsService）推送 proto 报文
    Then 解析与 OTLP/HTTP 同链路（服务名/级别/关联字段一致）逐条入缓冲，partialSuccess 恒为 0

  @INGEST-G2 @auto:xunit
  Scenario: gRPC 缓冲满背压
    Given 接入缓冲已满
    When gRPC Export 推送日志
    Then 响应 partialSuccess.rejected_log_records 计数丢弃条数（Collector 可识别降级）

  @INGEST-G3 @auto:xunit
  Scenario: 内置标准端口 gRPC 生效
    Given 服务启动（4317/4318/9200 内置固化，无需配置）
    When gRPC 客户端经 4317 端口 Export
    Then 4317 提供 gRPC 服务（纯 HTTP/2）且入库正常

  @INGEST-G4 @manual
  Scenario: OTel Collector gRPC 直连验收（e2e 待集成窗）
    When Collector 配置 exporters.otlp endpoint 指向 SData:4317
    Then traces/logs/metrics 三信号经 4317 入库（配置清单见 T113 的 otel-collector-example.yaml）

  @INGEST-G5 @auto:xunit
  Scenario: OTLP gRPC 三信号保留字段与部分成功计数
    Given 接入缓冲每次只容纳一条记录
    When gRPC 客户端分别推送两条日志、两条 span 和两个 gauge 数据点，每次推送后释放已接收的条数额度
    Then 每批仅接收一条记录并保留现有 OTLP 字段，partialSuccess 返回对应信号的一条拒绝记录

  @INGEST-AUTH1 @auto:xunit
  Scenario: 接入鉴权三态（T113 收口）
    When 请求分别携带 X-Api-Key、Authorization: Bearer <key>、Basic（username 任意，password=<key>）
    Then 有效接入凭据允许写入，缺失或错误凭据始终被拒绝，旧免鉴权设置不再开放写入

  @INGEST-MQ1 @auto:xunit
  Scenario: MQ 消息多种格式解码入库
    When 消费到载荷分别为 otlp-proto 字节、otlp-json、简单 JSON（对象/数组，或按字段映射提取）与纯文本行
    Then 解析出的日志记录字段正确（服务名/级别/正文/时间戳）且带来源标记（如 kafka:topic）
    Then json 格式行为与 POST /api/ingest/logs 一致（camelCase、缺省值填充）

  @INGEST-MQ2 @auto:xunit
  Scenario: 失败消息保持阻塞且不确认
    Given 消息源配置了解析规则
    When 收到损坏载荷、未知格式、空载荷或部分记录解析失败的消息
    Then 整条原消息保持未确认并退避重试，不入库保底记录也不推进后续消费
    And 转义写法的根级解析失败标记同样阻塞整条消息

  @INGEST-MQ-BLOCK-ISOLATION @auto:xunit
  Scenario: 阻塞状态按原消息隔离
    Given 同一主题有一条失败消息正在等待重试
    When 另一条消息成功提交，随后取消第一条消息
    Then 成功提交只增加自己的计数，第一条消息的阻塞和起始时间保留
    And 取消后清理第一条消息的阻塞状态

  @INGEST-MQ-PERSISTENCE-OLDEST @auto:xunit
  Scenario: 按仍在等待的消息显示持久化起始时间
    Given 同一主题有多条消息正在等待持久化
    When 较晚的消息先结束等待，随后最早的消息也结束等待
    Then 状态和历史采样先保留最早起始时间，再更新为仍在等待的最早起始时间
    And 最后一条结束等待后清理持久化起始时间

  @INGEST-MQ-SOURCE-ATTRIBUTES @auto:xunit
  Scenario: 写入规则来源并保留业务属性
    Given 一条消息包含无业务属性的记录和已有来源字段的记录
    When 消费者收到原消息的持久化回执
    Then 记录的根级来源由实例、配置规则和实际主题提供
    And 嵌套业务字段与其他属性保留

  @INGEST-MQ3 @auto:xunit
  Scenario: 缓冲满退避重试不丢数据
    Given 接入缓冲已满
    When 消费到日志消息
    Then 消费暂停退避重试、消息不确认（Kafka 不提交 offset / RabbitMQ 不 Ack / Pulsar 不 Ack）
    Then 缓冲恢复后消息全部入队，语义为 at-least-once 不丢数据

  @INGEST-MQ4 @auto:xunit
  Scenario: 未启用实例不建连接
    Given 无实例配置或实例均 Enabled=false / 缺连接串（默认）
    When 服务启动
    Then 消费管理器空转且不产生任何 broker 连接，宿主正常服务

  @INGEST-MQ7 @auto:xunit
  Scenario: 文本日志解析规则（regex/csv/logfmt/syslog）
    Given topic 分别配置 regex（log4j 形态命名捕获组）、csv（列索引映射）、logfmt（键值映射）、syslog（RFC5424/RFC3164）
    When 消费到对应形态的文本行（含多行消息与异常堆栈续行）
    Then 时间/级别（别名归一 warning→WARN、PRI→级别）/服务/正文按映射提取，未映射字段进 attributes
    Then regex 未匹配的续行并入上一条正文；首行不匹配则标记解析失败并阻塞原消息

  @INGEST-MQ8 @auto:xunit
  Scenario: 多实例配置热更新（管理器协调）
    Given 实例列表含可运行与不可运行（禁用/缺连接/白名单外规则）实例
    When 管理器读取实例列表计算期望集（指纹 = 配置 JSON）
    Then 仅可运行实例进入期望集且指纹稳定；配置变化产生新指纹触发对应实例消费者重启，其余实例不受影响
    And 混有无效规则时，只要存在有效主题就可运行，订阅保留全部有效规则的原顺序

  @INGEST-MQ-SHUTDOWN-BATCH @auto:xunit
  Scenario: 多个消费者同时停止时独立处理已退出的实例
    Given 两个消费者在收到取消后仍未退出，另一个实例更新配置，并有新实例加入
    When 管理器协调立即重试和配置变更
    Then 本轮发出全部取消请求，按一轮共享期限等待
    And 新实例和已经退出的实例及时启动，未退出的实例在后续轮次退出后才重建
    And 同批实例先后完成退出时，各自完成后即可重建

  @INGEST-MQ-SHUTDOWN-WAKE @auto:xunit
  Scenario: 超时的旧消费者退出后立即协调
    Given 后台管理器的旧消费者已超出共享退出窗口，期间它仍未退出
    When 管理器再次协调，随后旧消费者退出
    Then 再次协调直接保留旧句柄，退出前没有替代消费者
    And 退出后主动协调，并按最新配置启动替代消费者

  @INGEST-MQ-RETRY-CONFIG @auto:xunit
  Scenario: 立即重试按已生效的配置校验实例
    Given 后台已校验一版保存的配置，管理员随后保存启用、停用或新增实例
    When 管理员在下一次协调前请求立即重试
    Then 按刚保存的配置接受可运行实例，拒绝停用或不存在的实例
    And 保存的配置无法读取时按当前文件回退校验，无有效主题时拒绝重试

  @INGEST-MQ-RETRY-WAKE @auto:xunit
  Scenario: 重试突发请求合并唤醒并在后续轮次继续处理
    Given 后台正在等待第一个实例退出，两个实例同时收到重复的立即重试
    When 允许第一个实例退出并等待突发请求处理完成，再向第二个实例发出一条新请求
    Then 两个实例在处理这批请求时各完成一次重建
    And 最后的新请求再次唤醒后台并重建第二个实例

  @INGEST-MQ-RETRY-PRUNE @auto:xunit
  Scenario: 启动或停用期间清理失去目标的重试
    Given MQ 实例配置已启用，但暂未建立消费会话
    When 实例收到重复重试并完成启动，随后再次重试时被停用
    Then 首次启动和以后恢复启用都只建立一次会话
    And 实例运行期间的重复重试合并为一次重建

  @INGEST-MQ-SAVED-CONFIG @auto:xunit
  Scenario: 复用未变的已保存配置并按实例更新消费者
    Given SQLite 已保存两个运行中的消费实例和它们的主题解析规则
    When 管理器重复协调、原样保存，再修改其中一个实例的规则
    Then 配置未变时复用期望实例集，原样保存保留现有会话
    And 规则变更只重启其所属实例，无法读取已保存配置时重新检查文件回退
    And 恢复已保存配置后，重试只接受当前保存版本中的可运行实例

  @INGEST-MQ-FILE-FINGERPRINT @auto:xunit
  Scenario: 文件配置原地修改规则时识别受影响的实例
    Given 两个实例按文件配置运行，规则包含非 ASCII 字符和需要转义的字符
    When 管理器重复协调，再分别原地修改两个实例的规则
    Then 配置未变时保留两条会话
    And 每次规则变化只重建其所属实例的会话
    And 单轮配置读取失败时保留当前会话，修正后重新协调，主题列表扩容和缩回只重建受影响实例
    And 失败轮次中已移除的候选实例在修正后也不启动

  @INGEST-MQ-RUNTIME-PRUNE @auto:xunit
  Scenario: 清理已删除的实例时保留正在更新的活跃实例
    Given 一个运行中的实例正在更新主题，另有一个已删除实例和一个配置中已禁用的实例
    When 管理器执行一轮配置协调
    Then 已删除且已经退出的实例状态在主题更新结束前清理
    And 活跃实例保留原会话和本次主题更新，禁用实例保留禁用状态
    And 移除配置后，尚未退出的消费者保留运行态，退出后清理
    And 从配置移除禁用实例后，下轮也清理该实例的运行态

  @INGEST-MQ-RUNTIME-UPDATES @auto:xunit
  Scenario: 并发更新按完整规则键计数并保留最早的未完成写入
    Given 一个实例同时配置同名精确规则和前缀规则，以及一个名称仅大小写不同的规则
    When 并发接收、落库和确认消息，且同一规则的写入等待按加入顺序的逆序结束
    Then 每条规则独立累计，并保持仍在等待的最早开始时间
    And 最后一条写入结束或重复释放已完成的等待时，待落库数量保持为零

  @INGEST-MQ-PERSISTENCE-RECEIPT @auto:xunit
  Scenario: 写入回执同时更新落库和待确认状态
    Given 同一主题有两条消息正在等待持久化
    When 后发消息先提交，或某条消息失败及取消
    Then 成功回执移除自己的等待并按记录数记账，按消息数进入待确认
    And 其他消息的写入等待保留，失败和取消只清理对应写入等待

  @INGEST-MQ-SAMPLER-SESSION @auto:xunit
  Scenario: 缓冲背压期间的消费采样缺口按会话隔离
    Given 共享缓冲已满，同一配置规则的若干次采样尚未入队
    When 缓冲恢复并采样当前运行状态
    Then 同一会话的替换次数计入 sampling_gaps，新会话从零开始
    And 已移除规则的积压样本随当前活跃规则清理

  @INGEST-MQ-SAMPLER-DIAGNOSTICS @auto:xunit
  Scenario: 消费历史采样保留采集当时的状态和故障
    Given 一个 MQ 实例有两条等待落库的规则，另一实例空闲
    When 采样后、入队前，消费状态恢复并读到一次写入器故障
    Then 入队样本保留采集时的状态、计数及历史诊断 JSON
    And 每个有待落库规则的实例只发布一次本次写入器故障

  @INGEST-MQ-DELIVERY-SCOPE @auto:xunit
  Scenario: 同轮复用 SQLite 工作范围并隔离渠道异常
    Given 工作器顺序处理同轮的多个渠道
    When 正常查读状态，或有渠道在预留、调用发送器时发生异常
    Then 处理成功后清除跟踪状态，异常后重建 SQLite 上下文
    And 后续渠道读取当前启用状态，已成功预留的结果可在后续批次写回

  @INGEST-MQ-FAILURE-FIFO @auto:xunit
  Scenario: 告警队列持续补入新主题时先处理积压
    Given 告警合并队列已满，排在前面的主题收到新的失败
    When 工作器取出一条告警且新主题补入空位
    Then 原来等待的主题按首次入队次序处理
    And 同主题累计失败次数并保留最近一次提交的故障详情

  @INGEST-MQ-DELIVERY-IDLE @auto:xunit
  Scenario: 空闲轮次跳过配置读取，遇到故障后仍按最新配置投递
    Given 告警事件和待重试渠道都为空
    When 工作器处理空闲轮次，随后接收新事件并遇到配置读取失败或取消
    Then 空闲轮次跳过读取配置，未处理的告警保留
    And 下一轮使用重新读取的配置投递并写回状态

  @INGEST-MQ-DELIVERY-QUERY @auto:xunit
  Scenario: 两个 SQLite 模型分别执行渠道查询并恢复取消的任务
    Given 同一进程内有两种 SQLite 上下文模型
    When 第二种模型的工作器在读取渠道和冷却状态时收到取消
    Then 本轮取消且该渠道没有触发发送
    And 下一轮继续该渠道，两种模型处理的状态都能从数据库读回

  @INGEST-MQ-DELIVERY-OUTCOME-BATCH @auto:xunit
  Scenario: 单独预留后合批写回投递结果
    Given 同轮有多个 MQ 告警渠道需要发送
    When 工作器为每个渠道持久化冷却并执行发送
    Then 发送前已提交该渠道的冷却预留，完成结果按批写回
    And 批量写回失败后按渠道保存结果，已经执行的发送不会再调用发送器

  @INGEST-MQ-DELIVERY-SUPPRESSION-BATCH @auto:xunit
  Scenario: 冷却窗口内的抑制计数按批提交
    Given 多个渠道均有有效的冷却窗口
    When 同轮处理这些渠道的重复消费告警
    Then 最多 32 条抑制更新一起持久化，发送器调用次数不增加
    And 批次失败后逐渠道重试，已处理的计数不重复增加

  @INGEST-MQ-DELIVERY-CAPACITY @auto:xunit
  Scenario: 新告警状态按轮复用容量检查
    Given 多个渠道需要新建告警状态，SQLite 状态数接近 4096
    When 工作器预留冷却，某个渠道的预留或发送结果写入失败
    Then 同轮复用可用容量，新状态持久化后才占用容量
    And 预留写入失败后重读容量，发送结果写入失败时保留已经提交的容量占用

  @INGEST-MQ-DELIVERY-STATE-READ @auto:xunit
  Scenario: 一次读取渠道可用性和已有冷却窗口
    Given 渠道启用、停用或已删除，可能已有消息的冷却记录
    When 工作器处理该渠道的消费告警
    Then 一次 SQLite 查询同时读取渠道状态和冷却记录
    And 首次创建冷却记录时单独检查容量，禁用和已删除的渠道记录为 disabled

  @INGEST-MQ-DELIVERY-RETRY @auto:xunit
  Scenario: SQLite 异常仅影响相应告警渠道任务
    Given 两条消费告警分别配置多个渠道
    When SQLite 拒绝一个渠道的冷却预留或拒绝写入发送结果
    Then 预留前失败的渠道保留到后续轮次，其他渠道继续处理
    And 已成功预留的渠道保留冷却窗口，结果暂时显示未知，后续采样不会因此重发

  @INGEST-MQ-WRITER-INCIDENT @auto:xunit
  Scenario: 写入器故障期间按实例通知并补发
    Given 共享写入器发生故障并以同一原因重试
    When 同一故障期间陆续有消息进入不同实例的待落库队列
    Then 每个受影响实例在事件成功入队后只记一次通知
    And 事件队列满时在后续采样中重试仍受影响的实例
    And 故障分类改变或恢复后再失败时重新通知受影响实例

  @INGEST-MQ-SNAPSHOT @auto:xunit
  Scenario: 实例增删期间持续查询 MQ 运行态
    Given 一个已配置且连接的实例保持运行，其它实例同时加入和移除
    When 连续读取运行态快照和消费状态
    Then 快照成员按实例 ID 严格升序且无重复，持续运行实例的会话和主题稳定
    And 消费状态继续按配置列表合并运行态，正确显示禁用实例

  @INGEST-MQ9 @auto:xunit
  Scenario: 解析规则测试预览
    When 设置页提交样例文本与解析规则（POST /api/settings/mq-instances/parse-preview）
    Then 返回逐行映射结果（时间/级别/服务/正文/attributes）；规则未命中返回失败原因且行带 _parse_error 标记，不落库不进缓冲

  @INGEST-MQ5 @manual
  Scenario: Kafka 端到端消费
    Given 日志消费页新建 Kafka 实例（broker 地址、topic 与解析规则）并启用
    When otel-collector Kafka exporter 或 kcat 向 topic 生产日志
    Then 10s 内消费者自动启动，日志入库 logs 表并可查询；Kafka 宕机重启后服务存活并自动续消费不丢

  @INGEST-MQ6 @manual
  Scenario: RabbitMQ/Pulsar 端到端消费
    Given 日志消费页分别新建 RabbitMQ/Pulsar 实例（队列/topic 与解析规则）并启用
    When 向队列/topic 生产文本或结构化日志
    Then 手动确认逐条入库可查询；broker 断连恢复后自动续消费

  @INGEST-MQ10 @auto:xunit
  Scenario: 精确规则优先于最长主题前缀
    Given 同一消息源配置精确规则与多个重叠前缀
    When 收到匹配多个规则的日志
    Then 优先使用精确规则，否则使用最长前缀，且只解析一次
    And 同优先级同长度且都命中时沿用配置列表中第一条规则
    And 同一消息的接收、解码状态和落库记录归入同一规则

  @INGEST-MQ11 @auto:xunit
  Scenario: 日志持久化后才允许确认消息
    Given 日志正在等待批量写入
    When 存储尚未提交或等待被取消
    Then 消息保持未确认，只有成功落库后才完成确认等待

  @INGEST-MQ12 @manual
  Scenario: 三类消息源持续消费与动态发现
    Given 三类消息源均配置主题精确规则和前缀规则
    When 持续发送日志并在运行中新建匹配主题或队列
    Then 三类来源日志均可查询，新增主题或队列按对应前缀规则消费

  @INGEST-MQ13 @auto:xunit
  Scenario: 消费统计区分解析质量与持久化确认
    Given 一个消息源配置了主题规则
    When 收到正常消息和未知形状的结构化消息
    Then 未知形状计解析失败并保持未确认，只有整条消息完整解析并提交后才增加落库计数

  @INGEST-MQ15 @auto:xunit
  Scenario: 失败诊断独立于后续消息保留
    Given 消费消息解析失败并保持阻塞
    When 原消息重试后完整解析成功
    Then 最近失败的原因和时间仍可查询，恢复时间单独记录且失败期间没有确认

  @INGEST-MQ14 @auto:xunit
  Scenario: 主题速率空闲归零且会话隔离
    Given 多个实际主题按同一前缀规则消费
    When 持续空闲超过一分钟或重新启动消费者
    Then 空闲速率归零而会话累计保留，重新启动使用独立会话且不复活旧连接状态
