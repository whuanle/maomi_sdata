# store — BDD

> 关联：[sdd](sdd.md) · [tdd](tdd.md) · [sop](sop.md)

Feature: DuckDB 观测数据存储

  @STORE-PF22 @auto:xunit
  Scenario: 批量目录计数与单前缀枚举口径一致
    Given 管理目录包含旧物理表、新日视图和归档视图
    When 同时统计多个区分大小写的前缀并在删除日视图后重查
    Then 每项与该前缀独立枚举的数量一致，重复和重叠前缀各自计数

  @STORE-PF22 @auto:xunit
  Scenario: 按类型的队列深度跟踪实际入队与读出
    Given 共享队列混合多种记录并可能已满
    When 正常入队、整批拒绝、MQ 等待取消或写入器读出记录
    Then 只有成功入队且尚未读出的记录计入对应类型，MQ 回执仍等待落库成功

  @STORE-PF23 @auto:xunit
  Scenario: 接入字节预算按条目原始预留值清账
    Given 单条、批量或 MQ 记录已获得字节预留
    When 载荷发生变化且批次成功提交，或首轮失败后成功重试
    Then 失败期间保留预留值，提交后按入队时的值释放且不重复清账

  @STORE-PF24 @auto:xunit
  Scenario: 字节背压等待在预算可用后恢复
    Given MQ 接入记录正在等待字节预算
    When 提交释放预留、调参扩大预算或有等待请求取消
    Then 额度允许的请求恢复准入，仍不足的请求继续等待，取消的请求退出

  @STORE-PF25 @auto:xunit
  Scenario: 低水位凑批响应后来到达的 MQ 和水位变化
    Given 单个写入器正在等待低水位批次
    When MQ 开始等待回执、队列达到半批或等待截止
    Then 写入器进入落库，停止信号取消等待，MQ 仍在事务提交后收到回执

  @STORE-PF26 @auto:xunit
  Scenario: RUM 和 MQ 采样按载荷估算接入字节
    Given 共享缓冲接收 RUM 事件、会话、回放或 MQ 消费统计采样
    When UTF-8 文本和固定开销超过剩余预算，或正好占满预算
    Then 超预算记录不占额度并增加对应拒绝数，恰好够用的记录可入队且于提交后释放额度
    And 超预算的回放 beacon 返回 429，后续能入队的小分片返回 204

  @STORE-PF27 @auto:xunit
  Scenario: 写入器空闲时已提交的载荷可被回收
    Given 一个批次含日志正文和 RUM 回放分片
    When DuckDB 成功提交且写入器等待下一批
    Then 批次载荷可被回收，队列预留已清账，两条数据均可查询

  @STORE-PF28 @auto:xunit
  Scenario: MQ 消息有单条记录超过字节硬上限
    Given 一条 MQ 消息解码为多条日志
    When 其中一条记录的估算值超过本进程的预算硬上限
    Then 整条消息不入队；估算值仅超过当前可用额度的记录仍可等待释放或扩容

  @STORE-PF29 @auto:xunit
  Scenario: 调参为等待中的 MQ 大记录扩容
    Given MQ 记录未超过硬上限，但大于当前总预算，队列可为空
    When 两个连续周期检测到压力且预计内存用量满足安全线
    Then 字节预算扩到最小符合条件的等待记录估算值，按原有写入流程返回回执
    And 已取消的请求不再参与决定；普通水位扩容沿用原规则

  @STORE-PF30 @auto:xunit
  Scenario: 批量准入在通道不足时归还全部预留
    Given MQ 或其他单条生产者可占用物理通道空间
    When 已通过条数和字节闸门的批次无法完整放入通道
    Then 不发布任何记录，归还本批全部预留，按批次总条数统计拒绝

  @STORE-PF04 @auto:xunit
  Scenario: Rollup 仅重算前进水位附近固定迟到窗口内的桶
    Given 首轮回填已将水位写入 DuckDB，随后 DuckDB 连接管理器重启且水位前固定迟到窗口（10 分钟）内的桶又收到迟到指标
    When 再次执行 5m 与 1h 回填
    Then 从迟到窗口相交的第一个已关闭桶开始重新聚合
    And 更早的桶保持原样，水位与最后一个桶替换在同一事务提交

  @STORE-ROLLUP1 @auto:xunit
  Scenario: 小时回填按完整闭桶替换旧汇总
    Given 旧版小时汇总包含重复记录和未关闭的小时
    When 回填该关闭小时并收到迟到指标，或进程重启后再回填
    Then 按完整小时重新计算并替换重复记录
    And 未关闭的小时仅在关闭后进入汇总

  @STORE-PF04 @auto:xunit
  Scenario: 水位写入失败后事务回滚并在重启后恢复
    Given 最后一个 rollup 桶已有汇总，水位表约束会拒绝新的水位
    When 回填替换该桶并尝试推进水位失败，随后重启 DuckDB 连接并移除故障后重试
    Then 故障后重启仍保留原汇总和水位；重试更新迟到数据并推进水位

  @STORE-PF07 @auto:xunit
  Scenario: 记录源切换独占锁的持有时间
    Given 源切换操作已获取独占租约
    When 操作释放租约
    Then `sdata_store_source_switch_lock_hold_seconds` 直方图记录从获取至释放的时间，且与锁等待时间分开

  @STORE-PF09 @auto:xunit
  Scenario: MQ 一批日志只等待一个持久化回执
    Given 一批日志通过有界缓冲等待写入器
    When 缓冲接收完整批次且写入器提交事务
    Then 仅批次最后一条携带回执，回执在事务提交后完成，有等待者时跳过低水位等待

  @STORE-PF17 @auto:xunit
  Scenario: logs 天表列集规范时按固定列序落库
    Given logs 天表列集与建表 DDL 规范列序完全一致
    When 写入器批量落库日志
    Then 每行按固定列序直写、不再逐列字符串匹配，遗留列集自动回退通用分派路径

  @STORE-PF18 @auto:xunit
  Scenario: 落库 append 分段可观测
    Given 写入器批量落库任意域数据
    When 一次 flush 完成
    Then 行循环耗时、appender.Close 耗时分别计入 sdata_ingest_append_rowloop_seconds 与 sdata_ingest_close_seconds，行数累计进 sdata_ingest_append_rows_total

  @STORE-PF19 @auto:xunit
  Scenario: 分析查询在当前线程执行不跳线
    Given 分析查询的驱动异步调用底层同步执行
    When 查询进入执行阶段
    Then 不再经独立工作线程包装，预算截止仍由惰性 watchdog 周期取消中断原生查询

  @STORE-PF20 @auto:xunit
  Scenario: 本地冷存目录空判定短窗缓存
    Given 未配置 S3 且本地冷存目录不存在或无归档对象
    When 表解析器解析查询数据源
    Then 空判定按 60 秒窗口缓存，窗口内不再做目录 syscall；目录出现首个归档对象后最多延迟一个窗口可见

  @STORE-CACHE1 @auto:xunit
  Scenario: 查询结果短 TTL 缓存遵循原始时间边界
    Given DSL 查询固定历史范围且返回不超过 1000 行
    When 五秒内重复查询相同范围和条件，随后改变其中一个时间边界
    Then 相同查询可直接复用结果，改变边界的查询按新的完整范围执行

  @STORE-PF21 @auto:xunit
  Scenario: 成功写入后按入队时的预留量释放字节预算
    Given 同一个记录对象在两次入队时的载荷长度不同
    When 写入器成功提交包含两条队列项的事务
    Then 两项按各自入队时的大小释放预算，缓冲字节归零

  @STORE-S39 @auto:xunit
  Scenario: DSL 查询可选列式响应
    Given 查询范围含有日志
    When 分别请求对象行和列式行
    Then 两次响应的列序和值一致，字段与列名对齐，列式响应的对象行集合为空

  @STORE-S36 @auto:xunit
  Scenario: 持续回填和重启不重复放大汇总存储
    Given 同一批指标反复参与汇总
    When 连续回填并重新打开数据库
    Then 汇总数值幂等且存储增长受控，旧版写放大索引在引导时移除

  @STORE-S37 @auto:xunit
  Scenario: 汇总替换失败保留原结果且过期汇总被清理
    Given 汇总桶已有完整结果且部分桶超过指标总保留期
    When 新计算失败或取消并执行保留清理
    Then 原桶不被提前删除，只有过期桶被清理且保留期边界仍可查询

  @STORE-S38 @auto:xunit
  Scenario: 固定内存下接入查询聚合与整理混合运行
    Given 实例使用固定内存预算
    When 持续交错接入、宽结果查询、汇总和存储整理
    Then 日志完整提交且查询名额释放，数据库持续可用而不依赖重启


  @STORE-MEM1 @auto:xunit
  Scenario: 调整内存限制共享到所有查询连接
    Given 数据库已有打开的查询连接
    When 管理员调大内存限制或调整为较小值
    Then 已有及新连接均读取新的实例限制，线程配置不变且非法容量被拒绝

  @STORE-MEM2 @auto:xunit
  Scenario: 重启恢复管理员保存的内存限制
    Given 管理员已保存不同于文件默认的内存限制
    When 服务重新初始化数据库
    Then 引导存储结构前应用保存值且文件默认保持不变

  @STORE-S31 @auto:xunit
  Scenario: 查询资源受限且不阻塞批量接入
    Given 小内存实例已达到查询并发上限
    When 新查询等待准入或取消且日志进入缓冲
    Then 等待查询不执行且取消释放等待，日志仍可提交，结果读取期间保留查询名额

  @STORE-S32 @auto:xunit
  Scenario: 批量事务与后台存储写入互斥
    Given 存储写入门正在使用
    When 日志批次或存储整理等待写入且取消
    Then 不开始并行写事务且释放等待的表锁，后续批次可正常提交

  @STORE-S33 @auto:xunit
  Scenario: 内存失败重试不提前确认消息
    Given 某日志批次在提交前发生临时失败
    When 故障消除且原批次重试成功
    Then 失败时无部分落库与成功回执，重试保留记录标识且提交后才完成回执

  @STORE-S34 @auto:xunit
  Scenario: 日志列布局缓存随分区生命周期更新
    Given 日志分区已经缓存实际列序
    When 分区冻结或删除后重建
    Then 丢弃旧缓存并按新分区实际列序继续追加

  @STORE-S35 @auto:xunit
  Scenario: 存储资源故障安全分类
    Given 存储出现内存不足、数据库失效或读写故障
    When 查看共享写入器故障快照
    Then 返回对应安全原因且不含异常原文，数据库失效明确提示检查日志并重启


  @STORE-AGENT1 @auto:xunit
  Scenario: 只读分析统一读取浏览器事件冷热分区
    Given 浏览器事件和其他观测数据跨日保存在冷热层
    When 受限分析按逻辑数据源和项目查询
    Then 参数安全绑定且合并冷热结果，不暴露回放或内部存储位置

  @STORE-MQ5 @auto:xunit
  Scenario: 消费通知冷却与时序统计分开保存
    Given 消费通知已预留冷却窗口
    When 服务重新加载配置和通知状态
    Then 冷却元数据保留在元数据库且不因消费会话重建清零，消费统计仍按原时序存储查询

  @STORE-MQ4 @auto:xunit
  Scenario: 消费诊断兼容旧采样表并安全报告写入故障
    Given 消费采样表尚无诊断列且批量写入可能失败
    When 重复执行增量补列并读取故障快照
    Then 诊断可往返读取，故障原因不含异常原文且恢复时间与失败时间分开保留

  @STORE-S30 @auto:xunit
  Scenario: 告警查询受限且可取消
    Given 告警只评估近期热数据
    When 查询达到计数上限或执行超时
    Then 返回明确的计数下界或评估失败且释放执行资源

  @STORE-MQ3 @auto:xunit
  Scenario: 消费采样跨日保留独立会话
    Given 同一实例在不同日期和消费会话产生累计采样
    When 按实例与时间范围读取统计
    Then 返回对应采样且保留解析失败和采样缺口，不将不同会话累计求和

  @STORE-S9 @manual
  Scenario: 开发热更新忽略运行时数据
    Given 开发环境已启用代码热更新
    When 数据目录内的数据库或日志文件变化
    Then 不触发热更新且代码仍被监听，应用配置的默认行为不变

  @STORE-RES1 @auto:xunit
  Scenario: 存储资源采样不修改业务数据
    Given 数据库已打开
    When 后台采集资源用量
    Then 返回实际追踪内存、临时溢出、线程配置、数据库文件和数据卷容量且不触发写入

  @STORE-RES2 @auto:xunit
  Scenario: 对象存储统计只发布完整结果
    Given 对象存储需要多页列举
    When 后台统计配置范围的对象
    Then 仅完整成功后发布总字节数和对象数，失败或超时不发布部分总量

  @STORE-RES3 @auto:xunit
  Scenario: 对象存储配置切换隔离旧数据
    Given 旧目标已完成统计
    When 切换存储桶、前缀或凭据
    Then 立即清除旧目标的展示值并重新采样且不暴露原始异常或凭据

  @STORE-S8 @auto:xunit
  Scenario: 客户端会话支持只读分析
    Given 查询时间范围内存在客户端会话存储
    When 按项目条件执行会话统计
    Then 项目条件安全绑定且查询返回对应统计

  @STORE-MQ1 @auto:xunit
  Scenario: 日志落库完成回执与并发背压
    Given 多个生产者同时向有界缓冲写入
    When 缓冲已满或日志尚未落库
    Then 满载写入不会被误报成功，持久化回执仅在事务提交后完成

  @STORE-MQ6 @auto:xunit
  Scenario: 低流量凑批期间收到待确认的消息
    Given 普通日志正在等待凑批
    When MQ 消费者提交日志并等待落库回执
    Then 已排队的日志和新日志提前刷写，提交成功后才完成回执

  @STORE-MQ2 @auto:xunit
  Scenario: 旧日志表升级后继续追加
    Given 旧日志表已补齐来源和记录标识
    When 新日志批量写入该表
    Then 字段按实际列序正确落库并可查询

  @STORE-S1 @auto:xunit
  Scenario: 日志写入后可按服务与关键字查询
    Given 服务已启动且 DuckDB 建库完成
    When 接入一条 svc-a 的 ERROR 日志 body 含 "boom"
    Then 按服务 svc-a 与关键字 boom 查询应返回该日志

  @STORE-S1 @auto:xunit
  Scenario: 日志查询分页下推到 SQL
    Given 同一服务在近一分钟内写入多条按时间倒序的日志
    When 以 Limit=2 分别请求 Offset=0 与 Offset=2
    Then 第一页返回最新两条，第二页返回之后两条，不发生内存跳过导致空页

  @STORE-S2 @auto:xunit
  Scenario: 链路写入后可还原完整 trace 与统计
    When 写入同一 trace 的两个 span（其一状态为 error）
    Then 按 traceId 查询应返回 2 个 span
    Then trace 列表统计应显示 span 数 2、错误数 1

  @STORE-S3 @auto:xunit
  Scenario: 指标按步长聚合
    Given 五个连续的指标点位于同一分钟内或跨过整分钟边界
    When 按 60 秒步长查询平均值
    Then 每个桶返回自身的开始时间及其覆盖数据点的平均值

  @STORE-S4 @auto:xunit
  Scenario: 遥测最新值与聚合
    When 设备 dev-1 先后上报温度 20 与 22
    Then 最新值查询应返回 22
    Then 区间聚合应返回 temperature 序列

  @STORE-S5 @auto:xunit
  Scenario: 分析执行器拒绝写操作
    When 提交 DELETE 语句或多语句
    Then 执行应被拒绝

  @STORE-S6 @manual
  Scenario: 保留策略过期表清理
    Given 保留天数为 N
    When 存在早于 N 天的天表
    Then 该表被 DROP 且磁盘空间经 CHECKPOINT 释放

  @STORE-S7 @manual
  Scenario: 查询不存在的日期分表返回业务错误
    When 提交 SELECT 引用尚未创建的天表（如未来日期 logs_20270101）
    Then 返回 400 业务错误「查询的数据表不存在…」，而非 HTTP 500 裸异常

  @STORE-DSL1 @auto:xunit
  Scenario: 四域 DSL 编译为参数化 SQL（契约 C1）
    When 对 logs/traces/metrics/iot 各提交含 filters/sort/limit 的查询模型
    Then 编译产物为 SELECT 且一切外部值经 DuckDBParameter 绑定、表名来自 TimeTables 天表集合
    Then 白名单外字段/操作符/聚合函数拒绝并抛 400 BusinessException

  @STORE-DSL8 @auto:xunit
  Scenario: 热层与历史分区混查时保留聚合计数
    Given 查询时段含有活动天表、冻结快照、旧宽表和冷归档
    And 活动天表含有重复资源字典编号以及缺少资源的数据行
    When 查询日志或链路的分组聚合
    Then 每组计数与原始天视图一致，资源筛选和资源字段聚合仍返回字典中的值

  @STORE-DSL2 @auto:xunit
  Scenario: JSON 标签过滤走 json_extract_string
    When 过滤 attributes.k8s.pod（logs/traces）或 labels.host（metrics）
    Then 编译为 json_extract_string 列提取且路径非法字符被拒绝

  @STORE-DSL3 @auto:xunit
  Scenario: 时间分桶直方图与聚合
    When 提交 bucket.step=5m 与 groupBy/aggregations（count/avg/sum/min/max/quantile）
    Then 编译为 time_bucket 分组并输出 bucket/别名列，排序仅允许输出别名

  @STORE-DSL7 @auto:xunit
  Scenario: 统一查询保留空值类型
    Given 日志的资源字段为空
    When 分别以对象行和列式行获取结果
    Then 两种结果在对应字段位置都返回 JSON null

  @STORE-DSL4 @auto:xunit
  Scenario: DSL 聚合查询在真实 DuckDB 执行
    Given 落库三条日志（svc1×2、svc2×1）与两个同小时指标点
    When 按 groupBy service count 与 bucket 1h avg value 分别执行
    Then 返回 svc1=2/svc2=1 与单桶均值 15

  @STORE-DSL5 @auto:xunit
  Scenario: 比较操作符（gt/gte/lt/lte）
    When 过滤 duration_us > 100000（数值）、attributes.code >= 400（JSON）、ts < ISO 时间（时间）
    Then 数值/时间字段直接比较且参数绑定，JSON 字段经 TRY_CAST(… AS DOUBLE) 数值比较
    Then 字符串字段比较拒绝并抛 400（统一搜索页 HyperDX 式 field:>100 语法走此通道）

  @STORE-DSL6 @auto:xunit
  Scenario: 文本匹配按字面查找特殊字符
    Given 日志正文含百分号、下划线、反斜杠或中文片段
    When 用户按该片段检索
    Then 仅返回实际包含该片段的日志

  @STORE-DSL9 @auto:xunit
  Scenario: 指标均值按固定的 UTC 整点分桶
    Given 两个样本位于固定 UTC 整点前，或其中一个恰好位于整点
    When 查询编译器或执行器按 1 小时计算平均值
    Then 同桶样本合并为一个平均值，整点样本进入新桶

Feature: 冷存档与三段保留（T512，契约 C4/C5）

  @STORE-ARCH15 @auto:xunit
  Scenario: 只有归档台账已证实的 S3 来源才能执行过期删除
    Given S3 有来源未知的历史台账、来自旧端点的对象和来自当前端点的对象
    When 切换端点并重启后运行过期清理
    Then 仅当前端点匹配的主对象和索引可删除，其余台账和文件都保留
    And 写入新归档前校验已应用的 DuckDB SECRET，写入、行数校验与台账登记使用同一端点

  @STORE-ARCH7 @auto:xunit
  Scenario: 一天热存期归档上一完整日期的数据
    Given 日志启用冷存储且本地保留一天，昨天与今天均有数据
    When 后台执行自动归档
    Then 昨天的数据转入冷存储，今天的数据仍留在热层，重复执行不重复归档

  @STORE-ARCH8 @auto:xunit
  Scenario: 对象存储目标不作为本地目录处理
    Given 归档目标为对象存储地址
    When 准备归档目标
    Then 跳过本地文件删除和目录创建

  @STORE-ARCH1 @auto:xunit
  Scenario: 归档幂等（COPY→行数校验→台账→DROP）
    Given 超过热存期的历史天表（2 行）且未配置 S3（写本地冷存目录）
    When ArchiveService 单轮归档，随后再跑一轮
    Then 第一轮后台账（domain/day/objectKey/rowCount=2）、对象落盘、天表 DROP；第二轮零归档

  @STORE-ARCH2 @auto:xunit
  Scenario: 三段保留：归档即转冷、到期清理对象
    Given cold=30d：today-40d 与 today-10d 两个天表均先归档（归档即 DROP 热表，数据在冷层 parquet）
    When RetentionService 单轮清理
    Then 超过 hot+cold 的 today-40d 冷对象与台账行被清理；today-10d 在冷窗口内对象与台账存活

  @STORE-PF07 @auto:xunit
  Scenario: 过期冷对象删除不占用查询交接锁
    Given 单个已归档对象超过热加冷总保留期，且对象删除被故障注入阻塞
    When 保留任务清理过期对象并收到查询
    Then 查询不等待删除网络请求，删除前对象从候选目录隐藏；失败后能确认本地文件仍存在时恢复可查询性，结果不确定时下一轮继续核实和清理

  @STORE-PF05 @auto:xunit
  Scenario: Rollup、归档与保留串行共享维护门
    Given 维护任务持有并发上限为 1 的维护门
    When 两个维护任务同时进入且等待一个写入任务完成
    Then 第二个维护任务等待、取消可释放许可、摄取不因维护门而阻塞且维护等待计入可观测指标

  @STORE-PF06 @auto:xunit
  Scenario: 冻结批次 COPY 与词项索引不占写门
    Given 历史天表已冻结且写门被另一个目录切换持有
    When 归档执行 COPY 与词项索引构建
    Then 两项由克隆只读连接完成，冻结批次对象落盘且写门持有者不等待网络或聚合操作

  @STORE-ARCH3 @auto:xunit
  Scenario: 旧形态兼容（ColdDays=0 直接过期）
    Given HotDays=0 回退旧形态 DuckDb.Retention.Logs=5 且 ColdDays=0
    When 跑归档与清理
    Then today-10d 被直接 DROP、台账为空（与旧版行为一致）

  @STORE-ARCH4 @auto:xunit
  Scenario: 归档增强：行级 id、排序写、词项索引镜像
    Given 经写入器落库 3 行日志（services zeta/alpha/mike 乱序，正文含中文与英文 token，行级 id 由写入器赋值）
    When ArchiveService 单轮归档
    Then parquet 行含非空 id 且按 service 升序；data/cold-idx/logs/{day}.idx.parquet 存在且含 '超时' 二元组与 'ord42' token

  @STORE-ARCH5 @auto:xunit
  Scenario: 小时分片粒度（ArchiveGranularity=hour）
    Given 3 行日志跨小时 08/09，S3 设置 ArchiveGranularity=hour
    When ArchiveService 单轮归档
    Then 生成 2020110108/09 两个对象与对应索引镜像（分片内按 service 排序），其余 22 个空分片跳过；台账 (domain,day) 两行

  @STORE-COLD1 @auto:xunit
  Scenario: 台账驱动冷查询与本地冷目录兜底
    Given 台账 2 天（1 行 rowCount=0）或本地 data/cold 目录有归档对象
    When Resolve 查询区间
    Then 台账非空输出逐日精确路径（rowCount=0 排除，Glob 兜底互斥）；台账为空且无 S3 时输出本地目录通配

  @STORE-COLD13 @auto:xunit
  Scenario: 同名冷归档按完整对象键隔离本地缓存
    Given 不同桶或前缀有同域同名 Parquet，磁盘可能还保留旧目录的文件
    When 查询、预热并重启缓存服务，或单独失效其中一个对象
    Then 各对象只读取自身内容，单键失效只影响自身，旧路径不会被选为命中

  @STORE-COLD14 @auto:xunit
  Scenario: 保存其他 S3 端点后，同一对象键的缓存与预热隔离
    Given 两个 S3 端点有相同对象键但内容不同，旧端点已有磁盘缓存或在途预热
    When 保存新端点并查找、预热该键，或重新打开磁盘缓存
    Then 只使用新端点的缓存和下载，在途旧下载只写入原端点路径
    And 尚未开始的旧预热跳过，切回原端点时可再次读取原端点的缓存

  @STORE-COLD20 @auto:xunit
  Scenario: 旧版链路物理日表冻结失败时保留热索引
    Given 一个保留至今的链路物理日表有标准 trace_id 索引和额外索引
    When 额外索引阻止冻结改名，或冻结请求等待写入时被取消
    Then 热表、原有索引和可查询数据仍可使用
    And 解除阻塞并重试可冻结原数据，同日新建的活动分区可重建热索引

  @STORE-COLD21 @auto:xunit
  Scenario: 冻结或归档失败时继续处理独立日期和数据域
    Given 同一数据域的冻结批次、同日迟到数据和另一日期的热表，以及其他数据域的待归档表
    When 冻结或归档一个批次失败
    Then 同域同日后续对象等待下一轮，其余独立批次继续归档并发布台账
    And 扫描结束后报告所有批次失败，解除阻塞后只重试尚未完成的批次
    And 取消本轮时停止处理剩余批次并释放维护门

  @STORE-COLD22 @auto:xunit
  Scenario: 归档交接只发布已经提交的批次台账
    Given SQLite 已保存历史归档记录，源读取可并发执行
    When 归档首次加载台账，或提交当前批次及恢复已提交的冻结批次
    Then 首次全量加载期间查询仍能取得源读锁，提交时只合入当前批次
    And 同日迟到对象可追加，保留任务隐藏的对象保持隐藏
    And 提交后取消留下可恢复快照，下轮仅清理热副本，台账不重复

  @STORE-COLD23 @auto:xunit
  Scenario: 冷归档通过批次标记索引定位已发布的历史对象
    Given 旧 SQLite 台账包含标准批次、手工导入和无批次目录的对象
    When 新版本启动修补台账，并恢复冻结批次
    Then 唯一 GUID 标记按数据域和批次索引定位，支持历史台账日期与冻结日期不同
    And 多个可能标记或非标准批次继续按对象键匹配，修改对象键时清除旧索引标记
    And 已发布的对象和台账保持原样，重复启动不会重复回填

  @STORE-COLD24 @auto:xunit
  Scenario: 保留任务只筛选到期台账并按需刷新查询快照
    Given 冷归档含多域历史记录和独立的热冷保留天数
    When 执行一轮保留任务
    Then SQLite 按数据域和 UTC 日期索引只返回截止日期之前的候选
    And 到期当天、无效日期、冷层关闭的域和归属不明的 S3 对象继续保留
    And 没有到期对象及遗留隐藏项时无需全量刷新
    And 成功删除或仍有隐藏项待核对时同步受影响台账，失败重试和热表维护照常

  @STORE-COLD25 @auto:xunit
  Scenario: 保留清理增量同步已提交的台账删除
    Given 已加载的台账中有少量过期对象且可能存在同键引用
    When 对象删除、SQLite 提交、取消或后续成功重试
    Then 使用对象键索引核实仍存活的台账行，按行号更新快照及归档批次索引
    And 仍有效的同键引用可以继续读取主对象，未受影响的域快照继续可用
    And 仅在新快照发布后解除无引用对象的隐藏，已删除但台账未提交的对象留待重试

  @STORE-COLD26 @auto:xunit
  Scenario: 对象删除状态跨重启恢复
    Given 到期对象还在台账中
    When 删除前写入待删除状态，或主对象已删除而 SQLite 提交失败
    Then 状态写入失败时保留文件，状态写入成功时重启后保持隐藏
    And 原 S3 端点不匹配时等待恢复原端点，仍有有效同键引用时保留文件
    And 已登记删除可独立于新保留配置恢复，成功后清理台账与隐藏状态

  @STORE-COLD27 @auto:xunit
  Scenario: 有界批次合并提交冷归档删除状态和结果
    Given 多个对象达到保留期限
    When 保留任务每批最多登记 32 个对象
    Then 整批登记事务先于对象删除提交，已确认删除的台账在批次尾提交
    And 批量登记或结果提交失败时按对象隔离，未登记对象不发起删除
    And 取消时提交已确认删除，尚未执行但已登记的对象保持隐藏并可重启重试

  @STORE-COLD28 @auto:xunit
  Scenario: 并发清理已登记的 S3 冷归档
    Given 本批对象的待删除状态已写入 SQLite
    When S3 删除请求等待响应
    Then 最多同时清理 4 个 S3 对象组，每组先删日志词项索引再删主对象，本地对象仍串行清理
    And 删除失败的组保留待删除状态，其他组继续清理
    And 端点切换后继续按台账归属校验每个请求，不向替换端点发起删除
    And 取消时提交已确认完成的组，其余组在重启后恢复清理

  @STORE-COLD29 @auto:xunit
  Scenario: 保留任务仅在改变查询来源时等待读者退出
    Given 查询仍在读取当前数据源
    When 没有天表需要删除，也没有冷归档需要隐藏或更新
    Then 保留任务与新查询可继续完成
    And 删除到期热表或 MQ 日表、隐藏冷对象及发布台账更新仍与查询隔离
    And 只剩历史隐藏项待核对时，仅在发布更新时等待读者退出

  @STORE-COLD30 @auto:xunit
  Scenario: 保留任务在交接前准备冷台账快照
    Given 到期对象已清理，查询仍在读取当前台账
    When 保留任务核对对象引用并计算新快照
    Then 扫描和复制期间查询仍可使用当前快照
    And 独占期间校验并切换快照，再解除无引用对象的隐藏
    And 台账被并发重载时重新读取引用并计算，保留新快照中的有效引用

  @STORE-COLD31 @auto:xunit
  Scenario: 冷归档写入台账时查询继续读取冻结表
    Given 归档文件已完成校验，冻结表仍在提供查询
    When 写入台账或在写入后发布前重载台账
    Then 查询继续从冻结表读取该批数据
    And 独占切换后从冷归档读取并清理冻结表
    And 提交后取消时，下一次归档可用已提交的台账恢复发布

  @STORE-COLD19 @auto:xunit
  Scenario: 日表查询只枚举冻结归档对象
    Given DuckDB 管理多个 UTC 日期的日表和冻结对象
    When 查询单日、隐藏已发布对象或重新打开数据库
    Then 日表按日期定位，同窗内未发布的冻结对象按名称排序后追加
    And 重启恢复冻结对象，成功删除后从查询和管理清单移除
    And 开启 trace_id 索引的链路日表可以冻结和重建
    And 删除冻结视图或伴生表失败时保留同组对象以便重试

  @STORE-COLD18 @auto:xunit
  Scenario: 按 UTC 天定位查询窗，同时保留全域台账资格
    Given 某域台账分布在多个 UTC 日期，部分记录在保留任务中暂时隐藏
    When 搜索以带时区偏移的起止时间跨越 UTC 午夜，或查询窗口没有可见条目
    Then 候选只包括相交的 UTC 天，结束时间不包含下一天的边界
    And 已有域台账时不触发通配兜底
    And 窗口外已发布的冻结批次可依据仍可见的匹配条目隐藏热快照

  @STORE-COLD17 @auto:xunit
  Scenario: 本地双写分片缺失时读取匹配的 S3 副本
    Given 查询窗内有同批次、同日期和同行数的本地与 S3 归档台账
    When 本地文件丢失且远端副本符合当前已生效的桶与端点
    Then 仅选取 S3 副本，读取真实 Parquet，本地文件恢复后再次优先本地
    And 其他端点、日期或行数不一致的记录不作为本地副本
    And 按词项裁掉的远端分片不预热

  @STORE-COLD16 @auto:xunit
  Scenario: 空台账时，同域并发查询共享 S3 验存结果
    Given 当前路由下某数据域没有归档台账，多个查询同时首次需要 S3 通配
    When DuckDB 完成验存并返回匹配、空列表或拒绝访问
    Then 同域查询共用当次探测结果，从完成时起按各自窗口缓存
    And 等待者可以独立取消，探测者取消后由下一查询继续
    And 路由切换后的查询重新验存，历史路由的结果不沿用

  @STORE-COLD15 @auto:xunit
  Scenario: S3 查询使用实际生效的端点，切换时保留查询内的一致性
    Given 两个 S3 端点有内容不同的同名对象，台账记录旧端点和来源未知的历史对象
    When 新端点设置已保存，但旧端点上的查询仍持有源读锁
    Then 该查询从解析到读取均使用旧端点；它释放读锁后切换才生效
    And 新查询只选取当前端点匹配的分片和当前桶内的来源未知历史分片，旧端点台账不触发通配兜底
    And 禁用 S3 后不向 S3 发起冷读，DSL 与分析搜索不会沿用切换前的结果缓存

  @STORE-COLD2 @auto:xunit
  Scenario: 冷缓存命中与 LRU 淘汰
    Given 本地冷存对象 A/B 与 ColdCacheService（容量后压到 B 大小）
    When Warm A 命中后 Warm B
    Then A/B 均落 data/cache/cold 镜像；容量超限后最久未访问的 A 被淘汰、B 存活；Invalidate 删除缓存

  @STORE-COLD10 @auto:xunit
  Scenario: 冷缓存预热按对象合并
    Given 缓存未命中且同一对象被反复请求预热
    When 该对象排队或正在下载，其他对象也请求预热
    Then 同一对象只占一个预热位置，其他对象仍能入队；满队列丢弃及下载失败的对象可以在下次请求时重试

  @STORE-COLD12 @auto:xunit
  Scenario: 关闭冷缓存后丢弃待预热与未落盘的对象
    Given 一个冷归档对象正在下载，其他对象已排队
    When 保存关闭冷缓存并让当前下载结束
    Then 临时文件被清理，队列中的其他对象不发起下载
    And 再次启用后两个对象都可以预热

  @STORE-COLD3 @auto:xunit
  Scenario: 关键词候选分片裁剪（词项索引）
    Given 两天台账、仅 day1 有索引镜像（含 '超时'）
    When 分别以命中词、未命中词、无关键词 Resolve
    Then 命中=day1+day2（无镜像保守保留）；未命中=仅 day2（day1 被裁）；无关键词=全部保留

  @STORE-COLD11 @auto:xunit
  Scenario: 并发重建冷缓存索引时每个对象只计量一次
    Given 进程重启后内存索引为空，磁盘仍有可读的冷缓存文件
    When 多个查询同时命中同一批对象
    Then 每个对象的文件大小只累计一次；失效这些对象后计量清零且缓存文件已删除

  @STORE-COLD4 @auto:xunit
  Scenario: S3 兜底通配验存（空桶不连累本地查询）
    Given 已配置 S3 且归档台账为空（桶内尚无该域对象，或端点不可达/鉴权失败/桶不存在）
    When Resolve 查询区间
    Then 先以 glob() 验存：零命中或验存异常一律跳过冷层分支（fail-open，Debug/Warning 日志），查询仅走本地天表；
         验存命中才输出域级通配（与 read_parquet 同引擎同 SECRET，验存视角与后续查询一致）；
         read_parquet 对零命中通配会在语句 prepare 阶段抛 IO Error（No files found）把本地可查的搜索打成 500，此为验存存在的原因

  @STORE-COLD6 @auto:xunit
  Scenario: 验存探测窗口缓存与熔断（S3 故障不拖慢搜索）
    Given 探测发生在查询请求路径上（S3 故障时一次探测可能拖住整次查询）
    When 首次验存完成后按配置指纹+域缓存结果：命中 60s / 零命中 30s / 异常熔断 5min
    Then 窗口内后续 Resolve 不再触碰 S3：命中直接带通配、零命中/熔断直接跳过冷层，且不再重复告警；
         配置变更（端点/桶/前缀）自动换键立即重新探测；窗口过后自动重试恢复

  @STORE-COLD5 @auto:xunit
  Scenario: 冷启动重建设置页持久化 S3 SECRET
    Given 设置页保存过 S3 配置（SQLite setting 表 system:s3）且文件配置 SData:S3 为空，服务重启
    When StoreInitializer.StartAsync（晚于 DatabaseInitializer，SQLite 已就绪）
    Then 以 GetS3()（覆盖 &gt; 文件回退）为真相源 CREATE OR REPLACE SECRET sdata_s3（幂等），
         并把合并值同步回 SystemOptions.S3（S3ObjectStore/ColdCacheService 等读 _options.S3 的通道同源生效）；
         未配置 S3 时不建 SECRET（零行为变化）。
         缺此步骤时查询侧拼出 s3:// URL 而连接上无匹配 SECRET，httpfs 走默认 AWS 端点（报 in region '' + NoSuchBucket，
         请求根本没到自建 MinIO——连接测试正常因为它用表单值临时建 SECRET）

  @STORE-S3SEC @auto:xunit
  Scenario: S3 SECRET 端点归一化与 path-style
    Given 端点分别填 http://minio:9000、minio:9000（含/不含协议头）与结尾斜杠
    Then 均离线建 SECRET 成功且 ENDPOINT 为裸 host[:port]、URL_STYLE 'path'（IP 端点虚主机寻址无法解析）；仅填 http:// 视为未配置不建 SECRET

  @STORE-ARCH6 @manual
  Scenario: S3 冷对象超期清理（三段保留终点）
    Given MinIO 环境（configs/minio-compose.yml）与超过 hot+cold 的归档对象
    When RetentionService 单轮清理
    Then S3 对象、本地冷存对象、索引对象与本地镜像、台账行均被清理（逐台账行按对象键路由介质）；删除失败保留台账下轮重试

  @STORE-ARCH9 @auto:xunit
  Scenario: 四类数据归档后仍可查询
    Given 日志、指标、链路及会话关联数据已超过本地保留期
    When 自动归档完成
    Then 历史查询、会话事件与回放结果保持一致，项目之间互相隔离

  @STORE-ARCH10 @auto:xunit
  Scenario: 迟到数据与失败批次可恢复
    Given 历史数据已归档或某批次上传失败
    When 收到同日迟到数据并重试归档
    Then 历史对象不被覆盖，失败批次保留且补报数据可查询

  @STORE-ARCH11 @auto:xunit
  Scenario: 已发布批次重启后不重复计数
    Given 归档台账已发布但本地副本尚未清理
    When 服务重新启动并恢复归档
    Then 查询仅计数一次且恢复不重复发布对象

  @STORE-ARCH12 @auto:xunit
  Scenario: 分片计划双写并存（本地恒有、S3 按配置追加）
    Given BuildShardPlan 分别以未配置/已配置 S3 与 day/hour 粒度计算
    Then 本地键 data/cold/{domain}/{day[_HH]}.parquet 恒有（与 S3 桶内 {prefix}/{domain}/{day[_HH]}.parquet 结构同构）；
         配置 S3 后每分片追加 s3:// 键；hour 粒度一天 24 分片逐分片双键

  @STORE-ARCH13 @manual
  Scenario: 配置 S3 后归档双写本地与桶（本地磁盘冷备）
    Given MinIO 环境（configs/minio-compose.yml）且设置页保存 S3 配置
    When ArchiveService 单轮归档
    Then data/cold/{domain}/{批次}/{day}.parquet 与 s3://{bucket}/{prefix}/{domain}/{批次}/{day}.parquet 同时生成，
         台账各落一行（同 ShardName、行数一致）；词项索引本地镜像恒建、S3 远端索引随 s3 副本建；
         关闭 S3 后归档仅写本地（行为与旧版一致）

  @STORE-ARCH14 @auto:xunit
  Scenario: 双写全有或全无（任一目的地失败整轮失败）
    Given S3 配置指向不可达端点（写入顺序本地先、S3 后）
    When ArchiveService 单轮归档
    Then 本地副本先行落盘但 s3 COPY 失败 → 整轮失败不落台账，冻结天表保留待下轮重试（下轮 PrepareDestination 覆盖半写文件）；
         本地磁盘满同样阻塞归档批次（本地为硬性目的地）

  @STORE-COLD7 @auto:xunit
  Scenario: 双写分片查询本地优先去重与 S3-only 兼容
    Given 台账同分片存在本地与 S3 两行（派生相同 ShardName）或仅 S3 一行（升级前历史对象）
    When Resolve 查询区间
    Then 本地文件存在的双写分片仅收录本地绝对路径，S3 行不触发缓存预热；
         S3-only 分片仍解析 s3:// 路径（缓存命中/直读+预热）

  @STORE-COLD8 @auto:xunit
  Scenario: 冷层小时分片按 UTC 半开窗口选择
    Given 同一天包含相邻的标准小时归档及旧日归档
    When 查询只覆盖一个小时或跨过整点
    Then 只读相交的小时归档并保留当天的旧归档，起点包含、终点排除

  @STORE-COLD9 @auto:xunit
  Scenario: 预热仅处理查询保留的远端分片
    Given 部分远端归档已由本地词项索引确认不匹配
    When 执行带关键词的冷层查询
    Then 仅剩余候选分片会排队预热

## 视图门面与 resource 去重（2026-11-23）

  @ST-RES1 @manual
  Scenario: logs/traces 天对象为视图门面三件套
    Given 写入器为新的一天建表
    Then 库内创建 log_data/trace_data 窄表（resource_id 字典编码）、log_res/trace_res 字典表，
      以及暴露旧宽列序的 logs/traces 视图；查询层（LogStore 投影、DSL resource.xxx json_extract、
      冷层 parquet union、UI facet SQL）不感知物理布局变化

  @ST-RES2 @manual
  Scenario: 同一天同一 resource 只落一行字典
    Given OTLP 批次内多个 LogRecord 共享同一 resource 块（同引用）
    When 写入器批量落库
    Then ResourceInterner 以引用相等快路径去重，字典表仅新增 distinct 条目，数据行只写 resource_id；
      不同天、服务重启后雪花 id 仍全局唯一

  @ST-RES3 @manual
  Scenario: 旧版宽表天共存与自适应写入
    Given 升级前遗留的 logs_yyyymmdd 物理宽表
    When 写入器面对宽表天与视图天混合的批次
    Then 按 SELECT LIMIT 0 列布局自适应（宽表写 resource 原文、窄表写 resource_id），跨形态 UNION 查询列形状一致

  @ST-RES4 @manual
  Scenario: 视图天的冻结、归档与保留
    When 归档冻结视图天、保留策略删除过期天
    Then 伴生物理表在单事务内原子改名并重建宽列快照视图（归档 COPY/词项索引零改动），
      DROP 视图连带 DROP 伴生窄表与字典表；冷层 parquet 保持宽列格式

  @STORE-TRACE-FREEZE1 @auto:xunit
  Scenario: 默认索引下冻结旧链路分区
    Given 旧链路分区带关联标识索引和资源内容
    When 冻结该分区后收到同一天的迟到链路
    Then 旧链路和资源仍可从快照读取，迟到链路保存在有独立索引的新热分区

  @STORE-RES4 @auto:xunit
  Scenario: 资源内容在日志、链路及日期分区中完整可查
    Given 两天的日志和链路共享同一资源内容
    When 多次写入并在旧分区冻结后写入迟到日志
    Then 每个分区和冷备快照均能查回该资源，同一热分区重复写入复用字典条目

  @STORE-RES5 @auto:xunit
  Scenario: 追加失败后重试可查回资源
    Given 一批日志的资源已追加但日志行追加失败
    When 写入事务回滚后重试同一批日志
    Then 日志及其资源均可查回，资源字典只有一行该条目

## 缓冲自适应扩缩（2026-11-23）

  @ST-AT1 @manual
  Scenario: 高水位且有内存余量时扩容
    Given 接入流量使缓冲利用率连续 2 个 tick ≥80%（或发生丢弃）
    When 进程占用 + DuckDB 限额 + 新预算 ≤ 环境内存 × 85%（OOM 硬顶安全线）
    Then 缓冲容量与字节预算按 ×1.25 扩容（丢弃压力下批量上限同步提升），每次调整记录日志与原因

  @ST-AT2 @manual
  Scenario: 内存不足不越硬顶
    Given 环境内存余量不足以再扩容
    When 扩容判定触发
    Then 扩容被阻塞并记录警告，缓冲保持当前值继续按既有策略背压（429/丢弃计数），容器不被 OOM 杀死

  @ST-AT3 @manual
  Scenario: 持续空闲回缩到基线
    Given 缓冲利用率 ≤10% 持续 5 分钟
    When 缩容判定触发
    Then 容量与预算按 ×0.75 回缩（不低于环境基线），仅影响新准入，存量自然排空
