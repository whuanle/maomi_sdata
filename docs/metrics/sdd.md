# metrics — SDD

> 关联：[bdd](bdd.md) · [tdd](tdd.md) · [sop](sop.md) · 上游：[store](../store/sdd.md)

## 目标

指标查询与 Prometheus 兼容查询面：统一 DSL（C1，T310/T311）、长区间 rollup 分派（C6，T312）、PromQL 子集（T710–T712）。

## 组件

- Go：`go/internal/query/promql.go` 解析原有子集并生成绑定 SQL，单次解析天表集合，区间复用；`go/cmd/sdata/prometheus.go` 提供原 vector/matrix 与 bad_data 响应，JWT 必需。沿用 rate=(max-min)/窗口秒数及实现时的 without、offset 限制；单查询预算 30 秒，当前仅热表。

- `MetricsController`：既有指标查询（MetricStore 分桶聚合/序列浏览）。
- `POST /api/metrics/search`（T311）：C1 DSL，经 IQueryDslExecutor。
- `MetricsCoreModule`：注册 PromqlExecutor（T711）。
- `PromqlParser/Lexer/Ast`（T710）：手写递归下降，子集 = metric 名/四 label 匹配/rate/七聚合+by without/范围向量/offset；不支持二元运算/子查询/histogram_quantile（二期）。
- `PromqlSqlTranslator`（T711）：AST→参数化 SQL。语义约定：rate=(max-min)/range_seconds；即时=arg_max(区间末端)；by 输出指定标签；without 按剩余标签分组；冷层 read_parquet 合并；表集合由 ITableResolver 提供（>24h 查询建议走 rollup 表，见 storage-layout）。
- `PromController`（T711）：`GET /api/v1/query`、`GET /api/v1/query_range`（Prometheus JSON 形状，bad_data 错误），对接清单见 configs/grafana-note.md。
- `PromController` 的即时和范围响应把时间戳写为带可选小数的 Unix 秒数值，样本值仍是使用固定区域格式的字符串。范围点在序列化时逐个写入，每点共用相同的数值和时间格式。[Prometheus HTTP API](https://prometheus.io/docs/prometheus/latest/querying/api/#expression-query-result-formats)
- Unix 秒输入用十进制定点数转换为 UTC ticks，保留最多七位小数。即时和范围查询共用时间解析。即时查询缺省时间仍取当前时刻，明确提供的无效或越界时间返回 `bad_data`。

## 数据布局

metrics_{day}（name/ts/value/labels/kind）和 metrics_rollup_5m/1h（C6）。生产指标序列查询通过解析器读取时间区间内的冷热明细。内置小时汇总读取路径用于未注入解析器时的长区间 avg、sum、min、max、count。生产分派还需验证小时汇总覆盖、迟到数据和区间首尾。PromQL 查询走原始明细。

序列查询在聚合前把历史 SQL NULL 标签归入空标签对象。结果按标签与时间桶分组，取最后值时使用原始时间戳。明细与小时汇总按响应约定输出双精度数值，小时计数按汇总行的样本数累加。

明细和小时汇总共用标签筛选。完整标签键绑定为一个 JSON Pointer 路径段，按规范转义 `/` 和 `~`。纯数字键使用 JSONPath 的对象属性语法，避开数组下标匹配。每个条件精确匹配字符串值，缺失键和 JSON null 不命中空字符串。四个或更多条件先判断前两个，通过后用一次列表提取处理其余条件。[DuckDB JSON 函数](https://duckdb.org/docs/1.5/data/json/json_functions) · [JSON Pointer 规范](https://www.rfc-editor.org/rfc/rfc6901.html#section-3)

序列查询对筛选结果中的每种标签文本整理一次顶层键顺序，按顶层键和值归并。响应在整个区间采用同一个原始标签文本，保留已有 JSON 字段。非对象、无效 JSON 或存在重复键的历史标签按原文分组。可合并的明细聚合先按原文和桶计算中间值，平均值保留总和与样本数，最后值同时保留时间戳。p95 在归并后的标签组内计算全部原始样本。[DuckDB JSON 类型](https://duckdb.org/docs/1.5/data/json/json_type) · [DuckDB MAP 函数](https://duckdb.org/docs/1.5/sql/functions/map)

别名映射只保留存在多种文本写法的标签组。对可部分聚合的明细，单种写法直接返回第一次分桶结果，存在别名的行才再次聚合。p95 的两个分支都使用原始样本。小时汇总保留所有小时行，在应用查询步长后统一聚合。[DuckDB JOIN 文档](https://duckdb.org/docs/1.5/sql/query_syntax/from#semi-and-anti-joins)

## 关键决策

- .NET PromQL 的匹配器只比较字符串标签。历史无效 JSON、非对象及非字符串字段按缺失处理，匹配时等同于空字符串。`__name__` 缺失时回落到源指标名。正则用 RE2 整值匹配，点号默认可匹配换行。纯字面量用等值比较，最多八个纯字面量的析取使用绑定列表判断。[Prometheus 选择器](https://prometheus.io/docs/prometheus/latest/querying/basics/#time-series-selectors) · [DuckDB 正则函数](https://duckdb.org/docs/1.5/sql/functions/regular_expressions)
- 只含非空 `=` 和 `!=` 且不匹配 `__name__` 时，直接比较规范 JSON 值。一个普通正则与一个非空等值组合时，也保留 DuckDB 的筛选下推。其他条件一次提取绑定路径，在不同原标签上复用匹配结果。
- .NET PromQL 范围查询在单次请求内按完整标签键值集合索引响应序列。索引忽略属性枚举顺序，按序数比较名称及值。响应仍按序列第一次出现的顺序返回，点位继续按桶追加。
- 批量读取原标签列时，单次请求最多以 4,096 个指标名和原标签字符串组合复用已注册的序列。其他原标签继续按完整标签集合注册，历史文本的等价标签组沿用同一个响应序列。独立分组投影按各自列读取。
- 批量读取分组投影时，复用一个临时标签字典查找序列。首次出现的组接管字典并加入结果索引，命中已有组时清空临时字典供后续行使用。临时字典随请求释放，按标签全集的分组规则继续区分缺失、空字符串和大小写。
- .NET PromQL 将选择器已解析的非负 `offset` 用于采样窗口。冷热表解析和 SQL 均以偏移后的 UTC 区间为准，返回时间戳沿用请求的求值区间和步长。rate 回看左边界截到偏移后的采样起点，分批条件按采样边界精度判断。[PromQL 时间偏移规则](https://prometheus.io/docs/prometheus/latest/querying/basics/#offset-modifier)
- .NET 表达式时长和 HTTP step 共用十进制转换。乘法前检查整单位上界，乘法后核对 TimeSpan 的 tick 范围，转换时截去不足一个 tick 的部分。表达式错误报告字符位置，步长无效返回 bad_data。逐桶路径先比较剩余跨度再推进，末桶终点截到请求终点。
- .NET PromQL 解析完整表达式后要求到达末尾。数值必须有效且有限，只有 topk 和 bottomk 支持数量参数，截去小数部分后须落在 Int32 非负范围。解析失败时报告字符位置，执行器在解析成功后才访问存储。
- .NET 标签字符串支持单双引号中的控制字符、八进制和十六进制字节与 Unicode 转义，以及反引号中的原样文本。字节转义须组成有效 UTF-8。无转义字面量直接截取，含 NUL 的标签条件使用 BLOB 参数保留长度，由 DuckDB 解码后进行比较。[PromQL 字符串规则](https://prometheus.io/docs/prometheus/latest/querying/basics/#string-literals)
- .NET 嵌套 by 根据内层计划声明的标签名按列序号分组。标签名按序数匹配，缺失投影使用 NULL。响应按计划声明恢复标签名，与数值列、分桶列和大小写不同的标签各自独立。内层返回原始标签 JSON 时，使用绑定路径提取分组键。[PromQL 聚合运算](https://prometheus.io/docs/prometheus/latest/querying/operators/#aggregation-operators)
- 外层无分组或空 by 的归约同样按列序号给内层投影命名。聚合表达式引用独立的数值列，标签缺失或标签名与 value、bucket 相同均不影响。
- 普通 by 和 by 排名从原始标签一次提取绑定的路径列表，只保留字符串标签。损坏的 JSON、非对象、JSON null 及其他类型按缺失处理。指定 `__name__` 时，缺失的字符串标签可回落到源指标名。普通 by 按不同原标签复用分组键，聚合后再将规范 JSON 字符串解码为标签值。[DuckDB JSON 函数](https://duckdb.org/docs/1.5/data/json/json_functions)
- 选择器、by 和排名读取历史重复键时，按原对象顺序保留最后一个字符串值，与响应及 without 一致。单列读取只检查所需标签是否重复，批量读取在发现重复键时复用反向的键值列表。非空字面量筛选可跳过原文无目标且无转义的标签。查找结果不改变原始序列去重规则。
- 普通范围选择器在起点和步长与 DuckDB 微秒精度对齐时批量读取，每次最多 128 桶。SQL 按相对起点的桶号及原始标签分组，取样范围为半开区间。部分末桶使用实际结束时间。单桶和亚微秒边界沿用逐桶求值。[DuckDB 时间戳函数](https://duckdb.org/docs/1.5/sql/functions/timestamp#epoch_ustimestamp)
- .NET PromQL 先按原标签文本压缩样本，再按规范化的顶层标签对象归并序列。选择器保留最新非空样本的时间，用它比较不同原标签组。rate 保留各组极值，在窗口计算前合并等价标签。历史无效 JSON、非对象、重复键及 NULL 标签保留原先的分组身份。[DuckDB 聚合函数](https://duckdb.org/docs/1.5/sql/functions/aggregates)
- 显式正回看时长的 rate 在边界、步长和回看时长对齐到微秒时，每批计算最多 128 个窗口。SQL 按样本覆盖的桶号区间和原始标签预聚合最小值、最大值，再按桶合并极值。回看左边界截到请求起点，右边界排除，末桶使用实际结束时间。速率沿用 (最大值 − 最小值) / max(1, 回看时长的整数秒)。单桶、未指定正回看时长和亚微秒精度沿用逐桶求值。[DuckDB range 函数](https://duckdb.org/docs/1.5/sql/functions/list#range-functions) · [DuckDB UNNEST](https://duckdb.org/docs/1.5/sql/query_syntax/unnest)
- 作用于可分批选择器或 rate 的各层聚合沿用同一桶号，每批最多 128 桶。sum、avg、min、max、count 按桶及分组键归并，topk/bottomk 在每桶、每组内独立排名。最外层按桶排序。无分组的非排名聚合在每个有数据的桶合并全部序列，即时查询在空输入时也返回空结果。DuckDB 返回的宽整数聚合结果在响应读取时转为 PromQL 数值。[Prometheus 聚合运算](https://prometheus.io/docs/prometheus/latest/querying/operators/#aggregation-operators) · [DuckDB QUALIFY](https://duckdb.org/docs/1.5/sql/query_syntax/qualify)
- 查询计划记录结果是原始序列还是独立分组标签列。原始序列会将指标名映射为 `__name__` 并展开标签对象。分组标签按查询指定的名称读取，每个值保留为原始字符串。
- .NET without 每批对不同原始标签文本各生成一次分组键，剔除指定标签和指标名，按键名排序后关联回样本。普通聚合输出保留标签，排名使用这些分组键独立截断并返回原序列。历史无效对象按空标签读取，重复键保留最后一个字符串值。嵌套查询可按序号重建下层投影的标签对象。[PromQL 聚合运算](https://prometheus.io/docs/prometheus/latest/querying/operators/#aggregation-operators) · [DuckDB JSON 函数](https://duckdb.org/docs/1.5/data/json/json_functions)
- by 排名一次提取绑定的全部分组路径，输出入选序列的完整标签。缺失、非字符串和无效 JSON 的分组值按缺失处理，`__name__` 可取源指标名。排序键将 NaN 放在末尾，响应保留样本原值。

- 解析选型手写零依赖（对比见 STATE.md 决策日志 T710）。
- PromqlParseException 定义在 Metrics.Shared（Api 层 Controller 捕获转 Prometheus error，保持 Api→Shared 单向）。
- Grafana 直连：URL 指 SData 根，`/api` 全局前缀与 `/api/v1/*` 兼容路径吻合（configs/grafana-note.md）。

## 已知问题

- PromQL 查询未接入 rollup 分派（长区间原始表查询受 MaxQueryDays 约束兜底）。
- 无 lookback delta（取窗口末端 arg_max）。

## 指标曲线展示（2026-11-18）

- 指标页复用 `design-system/TimeSeriesChart`，与仪表盘统一图例、空态、时间轴和亮暗主题；开启 inside/slider 缩放，不改查询语义。共享实现见 [dashboard SDD](../dashboard/sdd.md)。
