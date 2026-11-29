# store — SOP

> 关联：[sdd](sdd.md) · [bdd](bdd.md) · [tdd](tdd.md)

## 配置

- 搜索告警的预算、热数据限制和超时处置见 [Alerts 运维](../alerts/sop.md)。不要用返回行数推断扫描成本；按生产近似数据复测搜索 P95 与摄取吞吐。

- `SData:DuckDb`：Path / MemoryLimit（默认 512MB）/ Threads（默认 2，0=自动）/ MaxConcurrentQueries（默认 1，钳位 1–32）/ QueryTimeoutSeconds（默认30秒，1–300）/ MaxQueryDays / Retention.{Logs,Traces,Metrics,Iot}。
- 内存限制可在管理员系统设置的 DuckDB 页签手动调大，保存立即生效、重启恢复；容量格式、资源余量及失败处置见 [Settings运维](../settings/sop.md)。文件 MemoryLimit 仅作未保存时的回退。
- 内存复发排查见[根因复盘](memory-root-cause.md)：启动核对有效内存和线程；资源采样Debug日志含类别，失败时限频Warning记录操作类型与类别。比较结果物化、聚合写放大和摄取积压，不把RSS缓存增长直接认定为泄漏；rollup旧索引启动移除，过期桶随指标总保留期清理。
- Rollup 每 30 秒运行；DuckDB 持久化水位，首轮覆盖 C6 窗口，后续及进程重启后只重算最近两个关闭桶。水位更新与最后桶替换在同一事务内。超过该迟到窗口的数据不会自动修正已生成的旧汇总；不要依赖重启来触发整窗回填，需另行执行受控回补。回填期间查询门仍受占用，只有替换桶的短事务占写门。
- Overview 资源采样：本地 15 秒、S3 完整分页 10 分钟（失败 1 分钟重试，30 秒预算）。S3 需 ListBucket 权限；无列举权限不代表归档不可用。统计只含配置前缀下当前对象，不是服务端磁盘容量。采样不写对象、不执行 CHECKPOINT。
- 消费统计为 `mq_consumption_yyyymmdd`，沿用日志热保留天数并按小时清理，不上传冷层。10 秒采样的累计数须按会话解释，不可跨样本求和；缓冲繁忙会合并采样并记录 sampling_gaps，不能作为消息审计账本。
- 消费统计 diagnostics 列启动时幂等补齐；失败批次保留重试时，在 Status 查看共享写入器的安全原因及失败/恢复时间。不要删除 WAL 或通过确认消息绕过失败。
- 消费通知冷却位于SQLite的 `mq_notification_state`，不要为恢复消费而清除此表，否则会重置通知限流。冷却与投递边界见 [Ingest运维](../ingest/sop.md)。
- Schema 手动管理：`dotnet run --project tool/SchemaSync -- duck`（幂等执行内嵌 DDL）。

## 常见问题

- 检查资源字段时，对比同一时间范围内的总行数与资源非空行数。回归包含跨天、日志与链路混写、归档后的迟到数据及失败重试。已落库且缺少字典条目的记录需从原始数据确认可否补录。

| 现象 | 处置 |
|---|---|
| 开发环境反复提示数据库 WAL 更新但无代码变化 | 更新宿主项目后重启 `dotnet watch`；`data/**` 已排除监听，不要删除 WAL。用 `dotnet watch --project src/SData/SData.csproj --list` 确认不含数据目录 |
| 写入后查询无数据 | 缓冲 ~200ms 才落库；确认 `/metrics` 的 `sdata_ingest_processed_total` 是否增长 |
| 查询报 "Only SELECT/WITH queries are allowed" | 分析通道只允许单条只读查询；SQL 字面量中不要出现写关键字（如注释含 DELETE 也会被拒） |
| `storage_memory` / Out of Memory | 先减少查询并发、线程和扫描范围，检查追踪内存及临时磁盘空间；默认 Threads=2/MaxConcurrentQueries=1。降低引擎内存配额会加重配额不足，不是通用修复；有宿主余量时才评估上调。`memory_limit` 不是进程总内存硬上限 |
| `database_invalidated` / FATAL | 引擎已失效，普通重试不能恢复；保存日志并修正资源预算后协调重启，禁止删库/WAL、强行确认或绕过回执。重启前内存批次不持久，未确认消息依赖 broker 重投，允许重复 |
| 查询大区间超时 | 区间超过 `MaxQueryDays` 会被拒绝；用聚合端点降采样 |
| 磁盘不释放 | 保留策略每小时执行 DROP + CHECKPOINT；过期 S3/本地对象删除、rollup 清理与 CHECKPOINT 均在源切换交接锁外执行。可手动 `CHECKPOINT` |
| 冷对象删除失败 | 日志会保留台账并将对象重新暴露给查询；下一轮幂等重试。主对象已删除但台账提交失败时保持隐藏，禁止手工删除台账绕过重试 |
| 到期 S3 归档被保留 | 核对台账 `s3_endpoint_key` 与归档发生时的端点记录。旧库移植时来源列为空，保留任务会跳过。切换端点前核对历史归档清单，完成归属核对后再处理旧对象 |
| 切换 S3 后部分历史冷数据不可见 | 切换等正在执行的查询释放源读锁。已知来源和当前端点或桶不符的分片暂停参与查询，有本地副本的分片可继续读取；切回原端点及桶后可重新读取。历史来源为空的记录沿用当前桶的读取规则，迁移时按归档清单核对同名对象 |
| 维护任务排队或停滞 | 查看 `sdata_store_maintenance_lock_wait_seconds`；Rollup、归档、保留只共享并发 1 的维护门，不占写门或查询名额。只取消维护任务或等待当前维护轮结束，不删除 WAL |
| 归档 COPY 或词项索引缓慢 | 冻结批次已不占写门；若写入仍受影响，先查维护门等待、源切换租约与磁盘/S3 延迟，保留台账不可手工删除 |
| 单个归档批次失败 | 从 `Archive candidate failed` 日志定位域、UTC 日期与表名，结合轮末错误排查。独立日期和域继续归档，同域同日后续对象等待下一轮。修复目的地或冻结依赖后核对重试台账 |
| 归档发布时查询等待 | 对照 `sdata_store_source_switch_lock_hold_seconds` 和 `sdata_store_source_lock_wait_seconds`。首次加载和 SQLite 写入在源切换锁外。锁内只发布当前批次并清理冻结表。若写入后取消，核对 SQLite 批次和冻结对象，下一轮以已提交台账恢复 |
| 大台账中归档恢复查找变慢 | 核对启动日志和 SQLite 的 `IX_ColdArchives_Domain_lookup_batch_id`。旧库首次升级会回填标记并建索引；有多个标记或外部修改过对象键的记录可继续按对象键匹配 |
| 保留任务扫描大台账 | 核对 SQLite 是否有 `IX_ColdArchives_Domain_Day` 和 `IX_ColdArchives_ObjectKey`。到期候选按域和 UTC 截止日期定位，删除后以对象键查仍存活的引用并增量更新快照 |
| 保留任务期间查询排队 | 对照 `sdata_store_source_switch_lock_hold_seconds` 和 `sdata_store_source_lock_wait_seconds`。没有到期热表、需删除的 MQ 日表或冷台账来源变更时，保留轮次无需申请独占锁。冷台账扫描和复制在锁外执行，发布及恢复可见性时仍取锁 |
| 重启后对象仍待清理 | 核对 `ColdArchives.delete_pending` 和已登记的 S3 端点。保留任务按待删除状态重试。仍有有效同键引用时保留对象；待删除对象出现其他引用时保留现场和台账 |
| 批量冷归档清理提交失败 | 核对 SQLite 错误和待删除状态。批量事务失败时按对象重试；未登记对象保留文件，已确认删除但台账仍在的对象继续隐藏，后续按同一状态恢复 |
| S3 并发清理后仍有部分对象待删除 | 每批最多同时清理 4 个 S3 对象组。查看「冷存归档 清理未完成」日志的对象键与错误，核对对应索引、主对象和台账归属。请求失败的对象按待删除状态重试；端点切换后，恢复原端点才会继续清理 |
| 冻结视图清理失败 | 核对 DuckDB 报错中的冻结视图与伴生表。删除事务失败后可以按同一冻结表重试，重启也会重新登记已有冻结对象 |
| 旧链路物理日表冻结遇到索引依赖 | 事务失败后原日表和索引仍在线。核对 DuckDB 的依赖错误和 `duckdb_indexes()` 中的额外索引，解除阻塞后可重新冻结 |
| 冷层查询报 No files found | 现版本已修复（@STORE-COLD4）：台账为空时兜底通配先经 glob() 验存，零命中/端点不可达一律跳过冷层分支，本地天表查询不受空桶影响；若仍复现说明运行的是旧版本，升级后重启即可 |
| 进程重启后冷缓存还未到上限就出现淘汰 | 核对 `data/cache/cold` 文件总字节及 `Cold cache evicted` 日志。用 @STORE-COLD11 验证并发命中重建索引后，每个文件只计一次；154 在容量恰好等于磁盘总字节时另做淘汰对照 |
| 升级缓存布局后首次查询回源 | 新版按完整对象键预热到 `data/cache/cold/by-key`。旧域目录里的文件不参与命中和新版 LRU；评估磁盘余量，回退窗口结束后可维护清理旧域缓存。`data/cold` 是实际本地归档目录，按归档保留策略处理 |
| 切换 S3 端点后首次查询回源 | S3 使用 `data/cache/cold/by-endpoint`，原端点缓存不会用于新端点。旧布局中缺少端点的 S3 缓存保留原文件，待回退窗口结束再按空间情况维护清理。切回原端点时可命中该端点已有缓存 |
| S3 连接测试报 Could not resolve hostname 且 URL 含 `bucket.http//` | 端点带了协议头进 ENDPOINT 的历史版本缺陷（已修复）；现版本端点可带/不带 `http(s)://` 前缀（自动剥离归一化），确认升级后再测 |
| 验存/连接测试报 `NoSuchBucket: The specified bucket does not exist` | 两种成因：① Bucket 在端点上不存在（S3 协议不自动建桶）——用 MinIO 控制台（:9001）或 `mc mb` 先建桶，或核对设置页 Bucket 名（示例里 `sdata` 是 AccessKey，示例桶名是 `sdata-cold`）；② 历史版本重启后 DuckDB SECRET 丢失，请求走了默认 AWS 端点（日志特征 `in region ''`）——现版本启动即按设置页持久化值重建 SECRET（@STORE-COLD5），升级重启即可。查询不受影响（fail-open + 探测熔断 @STORE-COLD6，每个窗口每域最多一次验存延迟，其余查询零开销走本地热数据） |
| 配置了 S3 后搜索页变慢 | 台账为空时，同域并发查询共享一次验存。自探测完成起缓存结果，命中 60 秒、零命中 30 秒、异常熔断 5 分钟。S3 路由变更后重新探测（@STORE-COLD6/COLD16）。排查时核对启动日志中的 `S3 SECRET created`，再测端点连通性 |
| S3 连接/冷读报无法解析 `bucket.192.168.x.x` 类域名 | IP 端点不能走虚主机寻址；本服务 DuckDB SECRET 固定 `URL_STYLE 'path'`（与 AWSSDK 通道 ForcePathStyle 一致），若自改 SECRET 去掉该项即复现 |
| 桶里只有连接测试对象，没有业务数据 | 确认已部署修复版；S3 页本地保留设 1 天并保存，数据保留页核对冷存>0（两页分别编辑本地与冷存天数）。UTC 零点后昨天的天表进入下一轮十分钟扫描；查看 `Archive sweep failed` 与 `Archived` 日志，核对业务目录 Parquet/索引和台账；连接成功不等于正式归档成功。归档恒写本地 data/cold/（本地冷备与桶内结构同构），配置 S3 后同时写桶（@STORE-ARCH13）；升级前仅写 S3 的历史对象无本地副本，查询走 S3 通道，不会自动迁移 |
| 归档后天表消失、数据变慢 | 该天表已转冷层 parquet（台账 `cold_archive` 可查对象键）；长区间走 `metrics_rollup_1h`（T312），冷层 parquet 经 read_parquet UNION 查询（T510） |
| 双写后磁盘占用翻倍 / 归档停滞 | 冷备双写并存：归档恒写本地 data/cold/（与桶内结构同构），配置 S3 后每分片同时写桶副本（@STORE-ARCH13）。本地磁盘满会阻塞归档批次（全有或全无 @STORE-ARCH14，本地为硬性目的地）——扩容 data 卷或关闭冷存；失败批次自动重试，不要手工删台账 |
| 双写分片本地文件缺失 | 查询按已生效的桶和端点选择同批次、同日期及同行数的 S3 副本。本地文件恢复后自动重新优先本地。若不存在可用副本，核对对应台账、端点及归档备份 |
| 冷查询范围没有可见归档 | 核对查询起止时间换算后的 UTC 日期和台账 `day`。已有域台账时，即使窗内没有记录或分片正在被保留任务隐藏，也只查询所选的精确路径 |

- 分析占位符 `{{sessions}}` / `{{rum_events}}` 统一解析当前范围的 RUM 会话/事件冷热来源；无来源时返回空结果。不要以客户端输入拼接表名。Agent 的目录、结构化查询与截断处置见 [Agents运维](../agents/sop.md)，冷完整性未知不能当作全量结果。

## 验收流程

- 验证 DSL 时间范围时，在边界上放置样本并按半开区间核对结果。压测应分别测量固定范围重复查询与每次变动边界的滚动查询。

1. `dotnet test tests/SData.Store.Tests` 全绿；本地 DLL 被占用时加 `-p:OutputPath=bin/MqVerify/`，不要停止他人实例。
   MQ 等待落库回执：writer 出错会保留批次重试，确认前故障由 broker 重投，可能重复；保留策略/队列 TTL 到期仍可能淘汰积压，不能承诺无限离线不丢。
2. 启动服务 → 接入样例数据 → `/api/logs`、`/api/traces/{id}`、`/api/metrics/query`、`/api/analytics/query` 均返回数据。

## 冷存储（MinIO）对接清单（T513）

1. `docker compose -f configs/minio-compose.yml up -d`（建桶：`... run --rm mc`）。
2. 在设置页「S3 冷存储」填写 Endpoint `http://localhost:9000`、Bucket `sdata-cold`、Prefix `sdata/archive`、Access Key `sdata`、Secret Key `sdata12345`，保存即重建 S3 SECRET，无需重启（S3 不再从配置文件读取）。端点带/不带 `http(s)://` 前缀均可（自动归一化为裸 host[:port]）；MinIO 的账号/密码即 Access Key/Secret Key（S3 协议仅此一种认证形式，设置页直接填入即可）。
3. 空桶首配验证（@STORE-COLD4，桶内尚无任何域对象时）：保存 S3 设置 → 连接测试（写 `.sdata-conn-test.parquet` 测试对象，空桶可写即通过）→ 立即对日志/指标/链路各域发起搜索与数据分析，均应正常返回本地热数据（glob 验存零命中跳过冷层，日志见 Debug「兜底通配零命中」；端点不可达时为 Warning「验存失败」，本地查询同样可用）。
4. 在设置页「三段保留」配置各域 HotDays/ColdDays（对应 `SData:Retention:{Domain}`），使存在待归档天表（或手工构造历史天表），等待 ArchiveService 一轮（≤10 分钟）。
5. 归档一致性验证：记下归档前台表查询结果 → 归档后天表已 DROP → 用 `POST /api/{domain}/search`（同 range）复查，结果一致（同 range 需在 MaxQueryDays 内）；台账核对 `SQLite cold_archive` 的对象键与行数（双写并存：同分片本地与 S3 各一行，行数一致）。
6. e2e（MinIO/真实 S3）无环境时标「e2e 待集成窗」；S3 超期对象清理同窗补验（本地冷目录清理已由阻塞/故障回归覆盖，网络删除不占源切换锁）。
- 冷缓存预热回归（@STORE-COLD10）：在缓存未命中期间重复请求同一个对象，同时请求其他对象。待下载结束后核对其他对象也已写入本地缓存；模拟一次下载失败，后续请求应能再次预热。
- 冷缓存热关闭回归（@STORE-COLD12）：在首个对象下载中且其他对象已排队时关闭冷缓存。待当前请求结束后核对临时文件已清理、其他对象未下载。重新启用并查询这些对象，核对预热恢复。
- 四类归档验收：logs/metrics/traces 与 rum_session/rum_event/rum_replay 分别核对对象、台账、归档前后查询。新批次目录不可手工合并覆盖；失败保留内部 archive 批次，重启自动恢复，禁止直接删除这些表。启动首轮仍等待十分钟，保存不是立即上传。
