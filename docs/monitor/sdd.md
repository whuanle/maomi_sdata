# monitor — SDD

> 关联：[bdd](bdd.md) · [tdd](tdd.md) · [sop](sop.md) · 上游：[store](../store/sdd.md)

## 目标

服务自身状态（/health、/metrics、/api/monitor/status）与总览页聚合（/api/overview/status）。AGENTS.md 第 5 节：服务状态只经 Monitor 模块，各模块不得自造状态接口。

## 组件

- Go 当前实现：`go/internal/store/status.go` 从实际目录一次收集七域天表并批量计数今日表，读取 DuckDB 有效内存限额。共享 writer 用固定七域原子计数分别记录 buffered/processed/dropped；HTTP 返回原域名及 buffer 枚举键，不再将全局总量复制到每个通道。存储读取异常显式失败并记录，缺表才表示零。
- Go 系统/容器采样、MQ 消费运行态、冷层资源快照仍属于迁移门禁，不能把当前热层计数通过视为 Monitor 全部行为完成。

- `MonitorController`（Api）：/health 与 /api/health（匿名、同一存活探针，后者兼容前端统一客户端）、/metrics（Prometheus 文本，匿名）、/api/monitor/status（登录）、/api/overview/status（登录，T314）。/metrics 暴露 `sdata_gc_heap_bytes` 与 `sdata_gc_collection_count_total{generation=0|1|2}`（进程启动以来累计回收次数，配合 Prometheus rate 观察 GC 调优效果）；数据源为 ResourceSampler 的 5 秒快照与 StatusResponse。
- `/metrics` 另外直接读取运行时 GC 累计暂停秒数和最近一次 GC 的已提交内存，并读取 Store 的本地采样快照提供 DuckDB 跟踪内存与 WAL 大小；相应采样失败或尚不可用时不输出该存储指标，不将旧值当作当前值。Store 的写门、查询门、源切换门、按表门等待，写入器追加/事务提交，以及 rollup/归档/保留作业耗时以低基数累积直方图输出；成功聚合/归档行数、清理表数、过期冷档台账行及被删 rollup 行通过累积计数器输出。
- `QueryStatusCommandHandler`：进程指标 + 缓冲统计 + 四域今日行数 + `mqConsumers`。MQ 快照经 Ingest.Shared 跨域契约读取，包含实例 ID、状态、进程累计落库数、最后落库时间与脱敏错误；无凭据，无额外状态端点。
- `QueryOverviewCommandHandler`（T314）：七个数据类型域（logs/traces/metrics/iot/rum_event/rum_session/rum_replay）的今日行数、天表数、通道健康（缓冲统计按 IngestKind 小写键映射：log/trace/metric/telemetry/rumevent/rumsession/rumreplay），存储用量（热层 = AppConst.GetPath() + DuckDb:Path 的 FileInfo.Length；S3 标志读取 Settings.Shared 有效配置，不表示已连接）。合并配置实例与 MqRuntime 快照，输出不含连接参数及原始异常的 MQ 摘要，并单独返回共享队列长度。

## 数据布局

- 总览的 MQ 区域按配置读取实例摘要，复用完整快照的状态优先级和计数逻辑。实例锁内一次聚合状态、落库数、时间和错误，略过不展示的主题对象及失败列表。
- `QueryMqConsumptionCommandHandler` 先确定配置实例范围，再复制相应运行态。单实例按 ID 查找，多实例从稳定成员清单筛出后复制，并以配置顺序组装；通知和历史复用同一实例 ID 集合。全量状态和后台采样仍可读取完整快照。

消费历史由 Store.Shared 的 `IMqConsumptionStore` 查询 DuckDB 日表，`/api/monitor/mq-consumption` 仅管理员可访问，历史范围最多七天、返回最多一万条并标记截断；实时与历史分开返回。其余数据量由 IIngestBuffer/IStoreInfo 聚合，资源由后台快照提供：ResourceSampler 每 5 秒采样系统与进程，Store.Shared 的 IStorageMetrics 提供本地存储与 S3 快照。GET 不触发远端列举。

## 关键决策

- 通道健康按数据类型维度而非接入协议维度：缓冲统计仅有 kind 粒度（http-json/otlp/esbulk 共享 log/trace/metric kind），协议级区分需按端点埋点，留待需要时演进。
- 今日行数批量统计：`QueryStatusCommandHandler` 与 `QueryOverviewCommandHandler` 经 `IStoreInfo.CountTablesAsync` 把各域当日表合并为一条 `UNION ALL` 查询，单次查询门获取 + 单次连接克隆取代逐域 count；未知/不存在表按 0 计，输出与逐表统计一致。
- `/metrics` 复用状态查询的进程、缓冲与四域今日行数，并省去仅详情页使用的历史表清单、配置和 MQ 摘要。指标以一个字符串缓冲区组装，使用固定 LF 换行与不随系统文化变化的数字格式。[Prometheus 文本格式](https://prometheus.io/docs/instrumenting/exposition_formats/#prometheus-text-format)
- 详情页和总览分别将四域和七域前缀交给 Store 批量计数，按输入次序填充响应的天对象统计。[Store 目录计数](../store/sdd.md)
- 总览的七域今日行数由进程单例 `OverviewTodayRowsCache` 一次批量统计，共用基于 UTC 日期和单调时钟的 5 秒快照。并发未命中只执行一次统计，取消或失败释放等待并允许后续请求重试。缓冲、存储、MQ 摘要随每个请求读取。
- 存储探测直接读数据库文件大小（Monitor.Core 经传递引用 AppConst），不给 IStoreInfo 增加契约面。
- 前端 api client 统一 `/api` 前缀，与全局 ApiRouteConvention("api") 对齐；overview 端点用 action 级绝对路由 `/api/overview/status`。
- Overview 仅轮询 Monitor 接口，每 10 秒刷新；移除日志/链路样本查询，今日总量采用七域 UTC 数据日期口径，落库/丢弃为进程累计。共享队列长度直接读取 Store 的总深度。总览通道与 `sdata_buffer_count` 使用按类型的队列深度。
- ResourceSampler 用 Process/Stopwatch 差分计算进程 CPU；Windows 用 GetSystemTimes/GlobalMemoryStatusEx，Linux 用 /proc/stat、/proc/meminfo，当前进程的 cgroup 挂载提供容器配额；macOS 用 Mach host_statistics/host_statistics64 与 sysctl hw.memsize，运行时读取页大小（兼容 4KB/16KB），可用内存按 free + inactive 估计，不等同于活动监视器口径。Mach host 端口引用每次采样后释放。系统可见资源不等于物理宿主，首次 CPU 差分前为空。
- S3 配置标志与最近列举状态分开；只读列举统计通过 Store.Shared 快照获取，范围、失败与旧值口径见 [store 设计](../store/sdd.md)。不调用写对象测试。MQ 空闲/历史落库不推断实时连通性。

- 日志消费 Status 与协议详情复用配置规则级运行快照，以名称和匹配方式定位各自状态、错误和速率；前缀规则只汇总并展示匹配数量，不展开实际主题。速率可用性按各规则状态判断，刷新失败隐藏旧速率；消息/记录最多两位小数、字节速率最多一位并去尾零，极小正值用精度下限表示。累计值与后端窗口不变。未恢复失败优先显示消费失败，不再显示正在消费；恢复后的失败只保留诊断历史。自动重试显示等待重试、次数、执行时间与倒计时，实例立即重试经管理员确认后由管理器串行重建。

- Status 阶段诊断与查询故障分离：请求预算 8 秒，区分 HTTP/响应解析/契约错误，保留失败时间和重试；消费显示阻塞消息数、最早阻塞时间、持久化等待、待确认及各阶段最近失败。解析失败不再入库保底或跳过，完整解析与提交前不允许确认。共享 writer 失败由缓冲安全快照返回，区分内存不足、数据库失效和磁盘错误；成功后记录恢复时间，Status 完全隐藏已恢复的共享写入故障，仅未恢复故障显示告警，不返回异常原文。

- 消费重试与通知状态继续由Monitor暴露；通知失败与消费失败分开，冷却截止和抑制次数来自Ingest安全镜像。重试操作仅管理员可用，不修改Enabled或已确认消息。

## 已知问题

- Prometheus 文本与 /metrics 端点名与 OTLP /v1/metrics 无冲突（路径不同）。
- 通道健康"健康"定义暂为 dropped == 0，比率阈值待实际运行数据校准。

### 自动调参状态（2026-11-23）

- `AdaptiveTuningService`（Store.Core，BackgroundService，10s tick）：输入 `IResourceSnapshotProvider.Latest`（ResourceSampler 双注册）与 `IngestBuffer.GetStats()`；高水位（≥80% 连续 2 tick 或发生丢弃）且内存余量满足「进程占用 + DuckDB 限额 + 新预算 ≤ 环境内存 × 85%」时 ×1.25 扩容（硬顶由环境内存推导），空闲 5 分钟 ×0.75 回缩到 `ITuningState` 基线；DuckDB 内存/线程/并发为启动静态基线不做运行中调整。
- `/api/monitor/status` 响应新增 `tuning`（`TuningSnapshot`：当前各生效值、最近调整时间/原因/次数）；前端总览页 ResourcePanels 增加只读「自动调参」面板（旧后端字段缺失时隐藏）。
