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
| .NET PromQL 的 offset 查询值待核对 | 在下移后的 UTC 采样区间检查天表和冷存档，单独按请求区间核对响应点的时间。例如 `cpu_usage offset 1d` 读取前一天的样本，并将值画在当前请求的时间轴上 |
| PromQL 范围查询耗时高 | 对照区间、步长、命中序列数和响应点数。比较相同查询的执行耗时与托管分配，确认开销来自分桶查询还是合并结果 |
| 点数较多的 PromQL 查询托管分配偏高 | 记录点数、实际序列数、分组标签列数和步长。按点数与序列数分别核对跨桶重复分组和每桶新分组的响应组装开销 |
| 同一序列同桶出现多个 PromQL 点 | 核对原始标签的键和值及数据来源。属性顺序不同的等价 JSON 对象归为同一序列。历史非对象、无效 JSON 和重复键仍需检查原始文本 |
| 普通范围选择器执行多次 DuckDB 查询 | 对齐到微秒的普通选择器每批最多执行 128 个桶。可在隔离测试中用 DuckDB 查询锁计数差值核对分批次数，并检查是否存在亚微秒边界或逐桶运算 |
| rate 范围查询执行多次 DuckDB 查询 | 先核对表达式是否直接指定正回看时长以及起止、步长是否对齐到微秒。对照性能时分别测量回看时长大于和小于步长的场景，对照各桶结束时间、有效样本极值和速率 |
| PromQL 范围聚合返回异常 | 核对每个时间桶的序列桶末值或 rate 窗口结果，再按各层分组键对照聚合值。无分组时每个有数据的桶只有一个聚合点。符合精度及回看条件的单层和嵌套聚合都可用查询锁计数核对批次数 |
| PromQL 中的 name 或 labels 分组标签缺失 | 对照查询的 by 标签列表和响应的 metric 对象。分组后的标签名保持原样，labels 自身的字符串保留完整 |
| PromQL 嵌套 by 的分组标签缺失 | 逐层核对 by 标签列表和大小写。外层只能按内层保留的标签分组，已被内层聚合丢弃的标签无法从原样本恢复 |
| PromQL by 的历史样本出现在无相应标签的组 | 对照热表及冷存档的原始标签对象。非字符串和损坏的标签按缺失处理，合法空字符串保留。指定 `__name__` 时还需核对物理指标名 |
| PromQL without 的聚合或排名结果不符 | 核对排除列表和剩余标签。普通聚合按剩余标签组输出，排名按同一分组独立选 K 个并保留原序列标签 |
| topk/bottomk 每桶结果不一致 | 核对每桶的最后样本、分组标签和排序方向。每组独立选至多 K 个，NaN 排在可比较值之后。截止位置有并列值时，具体入选的同分序列可能不同 |
| Grafana 探活失败 | 确认账户读权限；URL 填 SData 根（Grafana 自动追加 /api/v1）；防火墙放行 5300 |
| 长区间查询慢 | >24h 建议走 DSL search（自动 rollup 分派）；PromQL 直查原始天表受 MaxQueryDays 兜底 |
| 序列缺标签 | labels 为 JSON 字符串列，查询经 json_extract_string 提取；确认写入侧标签完整 |

## 验收流程

- Go：在 `go` 目录执行 `go test -tags duckdb_use_lib ./cmd/sdata -run TestPrometheusQueriesReturnRealSamples`，应验证选择器 70、区间速率 0.5、非法表达式 bad_data 和面板毫秒精度；请求需携带 Bearer 登录令牌。

1. `dotnet test tests/SData.Metrics.Tests`（解析 42 + 端到端 4）。
2. Grafana Prometheus 数据源对接（configs/grafana-note.md 4 步；无环境时 e2e 待集成窗）。

- 指标页时间缩放仅改变展示窗口；重新查询仍使用页面查询区间。共享组件排障见 [dashboard SOP](../dashboard/sop.md)。
