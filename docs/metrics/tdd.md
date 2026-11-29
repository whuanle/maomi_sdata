| @METRICS-PROM1 | `tests/SData.Metrics.Tests/PromqlExecutorTests.Rate_EndToEnd_ReturnsPerSecondDelta` | 通过（2026-11-15，Metrics.Tests 46/46） |
| @METRICS-PROM2 | `PromqlExecutorTests.SumBy_GroupsByLabel` / `Topk_And_RangeQuery` | 通过（2026-11-15） |
| @METRICS-PROM3 | `Topk_And_RangeQuery`（matrix）+ `InvalidExpression_ThrowsParseError` | 通过（2026-11-15） |
| @METRICS-S1 | `ui/src/design-system/__tests__/charts.test.tsx`、`Chart.test.tsx` | 2026-11-18：全量前端 209/209，构建通过；指标页缩放的浏览器交互验收待完成 |
| @METRICS-GO1 | `go/cmd/sdata/prometheus_parity_test.go` | 2026-11-22：真实临时 DuckDB 定向通过，selector/aggregate=70、rate=0.5、bad_data 与面板毫秒精度；PromQL 仅对齐当前 C# 子集 |
| @METRICS-PROM9 | `PromqlExecutorTests.QueryRange_HttpKeepsSubsecondPointsDistinct`、`Query_HttpPreservesFractionalUnixSecondsAndStringValue` | 2026-11-30：基线复现 3 项，本地及 154 各 49/49。使用实际 HTTP、MVC JSON 与 DuckDB，覆盖毫秒步长、部分末桶及即时查询的小数秒 |
| @METRICS-PROM10 | `PromqlExecutorTests.QueryRange_HttpKeepsSubsecondPointsDistinct`、`Query_HttpPreservesFractionalUnixSecondsAndStringValue`、`Query_HttpRejectsInvalidTimesAsBadData` | 2026-11-30：基线复现 5 项，本地及 154 各 54/54。覆盖即时和范围的七位小数秒、RFC3339 对照及无效和越界时间 |
