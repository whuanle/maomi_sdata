# metrics — SOP

> 关联：[bdd](bdd.md) · [sdd](sdd.md) · [tdd](tdd.md)

## 配置

- 无 metrics 专属配置；查询跨度受 MaxQueryDays 约束。
- Grafana 对接清单：configs/grafana-note.md。

## 常见故障与处置

| 现象 | 处置 |
|---|---|
| `/api/v1/query` 返回 bad_data | 表达式超出 PromQL 子集（二元运算/子查询不支持）；错误消息含位置定位 |
| PromQL 标签筛选结果少于预期 | 按完整标签值编写正则。需要匹配后缀或前缀时，在对应位置加 `.*`。标签不存在时按空字符串判断，可用 `host!=""` 筛掉缺失或为空的标签 |
| PromQL 范围查询耗时高 | 对照区间、步长、命中序列数和响应点数。比较相同查询的执行耗时与托管分配，确认开销来自分桶查询还是合并结果 |
| 普通范围选择器执行多次 DuckDB 查询 | 对齐到微秒的普通选择器每批最多执行 128 个桶。可在隔离测试中用 DuckDB 查询锁计数差值核对分批次数，并检查是否存在亚微秒边界或逐桶运算 |
| rate 范围查询执行多次 DuckDB 查询 | 先核对表达式是否直接指定正回看时长以及起止、步长是否对齐到微秒。对照性能时分别测量回看时长大于和小于步长的场景，对照各桶结束时间、有效样本极值和速率 |
| topk/bottomk 每桶结果不一致 | 核对每桶的最后样本和排序方向。截止位置有并列值时，具体入选的同分序列可能不同 |
| Grafana 探活失败 | 确认账户读权限；URL 填 SData 根（Grafana 自动追加 /api/v1）；防火墙放行 5300 |
| 长区间查询慢 | 核对请求范围、分桶步长及冷热分片数。生产指标序列与 PromQL 都读取原始明细。PromQL 受 MaxQueryDays 配置约束 |
| 序列缺标签 | labels 为 JSON 字符串列，查询经 json_extract_string 提取；确认写入侧标签完整 |
| 带点号或方括号的标签未命中 | 在序列查询的 `labels` 中传入原始键名，例如 `host.name`。回查冷热记录中的顶层标签和值，空字符串要求标签存在且值为空字符串 |
| 无标签序列在同一时间桶重复出现 | 同桶的 SQL NULL 与 `{}` 归为同一序列。核对版本及桶内样本聚合，尤其是跨冷热的查询 |
| 同一组标签在同一桶出现两条序列 | 核对热表与冷归档的顶层标签和值。顶层键顺序和 JSON 空白差异可归并，标签 JSON 类型需要一致。历史非对象或重复键可回查写入记录 |
| 序列查询归并耗时高 | 分别统计查询范围内的标签组合数及同组标签文本的写法数。检查耗时是否集中在 p95 或高基数查询，并保留相同时间范围及采样量做对照 |

## 验收流程

- Go：在 `go` 目录执行 `go test -tags duckdb_use_lib ./cmd/sdata -run TestPrometheusQueriesReturnRealSamples`，应验证选择器 70、区间速率 0.5、非法表达式 bad_data 和面板毫秒精度；请求需携带 Bearer 登录令牌。

1. `dotnet test tests/SData.Metrics.Tests`（解析 42 + 端到端 4）。
2. Grafana Prometheus 数据源对接（configs/grafana-note.md 4 步；无环境时 e2e 待集成窗）。

- 指标页时间缩放仅改变展示窗口；重新查询仍使用页面查询区间。共享组件排障见 [dashboard SOP](../dashboard/sop.md)。
