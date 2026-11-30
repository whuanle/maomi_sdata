| @METRICS-PROM1 | `tests/SData.Metrics.Tests/PromqlExecutorTests.Rate_EndToEnd_ReturnsPerSecondDelta` | 通过（2026-11-15，Metrics.Tests 46/46） |
| @METRICS-PROM2 | `PromqlExecutorTests.SumBy_GroupsByLabel` / `Topk_And_RangeQuery` | 通过（2026-11-15） |
| @METRICS-PROM3 | `Topk_And_RangeQuery`（matrix）+ `InvalidExpression_ThrowsParseError` | 通过（2026-11-15） |
| @METRICS-PROM4 | `PromqlExecutorTests.LabelMatchers_UseEmptyAndWholeValueSemantics`、`RangeLabelMatchers_ReturnEachNonMatchingValueInItsOwnSeries` 与 `LabelMatchers_TreatHistoricalNonObjectsAndInvalidJsonAsAbsent` | 基线复现 15 项，本地及 154 各 65/65。覆盖真实 DuckDB 即时与范围查询、四种匹配器、完整正则、空值及历史数据形状 |
| @METRICS-PROM5 | `PromqlExecutorTests.RangeSeries_UseCompleteLabelSetsAndKeepFirstAppearanceOrder` | 基线契约通过，候选本地和 154 各 66/66。覆盖键顺序、大小写、缺失和空值边界，逐一校验序列顺序和时间戳 |
| @METRICS-PROM6 | `PromqlExecutorTests.SelectorRange_*` 和 `RangeRateAndTopk_PreserveLookbackAndPerBucketTopResults` | 131 桶用例查询次数 131→2。本地及 154 各 70/70，覆盖跨日冷热、空桶、末尾半桶、批次边界、亚微秒范围及逐桶运算 |
| @METRICS-PROM7 | `PromqlExecutorTests.RankedRange_*` 和 `RankedQueries_SortBySamplesWhenGroupLabelSharesAColumnName` | 基线复现 3 项，本地及 154 各 77/77，覆盖上下排名、跨日、空桶、部分末桶、并列、K=0 及同名标签 |
| @METRICS-PROM8 | `PromqlExecutorTests.RateRange_*` | 基线四项返回值校验通过，查询次数分别为 6、6、6、131。候选降为 1、1、1、2，本地及 154 各 81/81，覆盖跨日冷热、重叠及间隔窗口、部分末桶和批次交界 |
| @METRICS-PROM11 | `PromqlExecutorTests.AggregateWithoutGrouping_CombinesSeriesAndKeepsEmptyWindows` | 2026-11-30：基线五种运算各复现两个同标签结果。候选本地及 154 Metrics 各 93/93，验证单值、空桶及空即时结果 |
| @METRICS-PROM12 | `PromqlExecutorTests.AggregateRange_*` | 2026-11-30：冷热分组五项查询次数 5→1，两项聚合 rate 由 131→2。候选本地及 154 Metrics 各 93/93，覆盖分组别名、跨批次及部分末桶 |
| @METRICS-PROM13 | `PromqlExecutorTests.AggregateProjection_PreservesLabelsWithPhysicalColumnNames` | 2026-11-30：sum 与 topk 的基线用例均复现标签错误。候选本地及 154 Metrics 各 95/95，覆盖即时、范围、普通字符串和 JSON 文本 |
| @METRICS-PROM14 | `PromqlExecutorTests.WithoutAggregate_*` | 2026-11-30：基线七项失败，候选本地及 154 Metrics 各 104/104，覆盖五种聚合、实际 Parquet、空桶、部分末桶、属性顺序、历史标签及嵌套投影 |
| @METRICS-PROM15 | `PromqlExecutorTests.RankedWithout_SelectsKPerGroupAndKeepsInputLabels` | 2026-11-30：基线两个排名用例只返回一个全局结果，候选验证即时和范围每组各选一个，保留原序列标签。纳入同一 104 项回归 |
| @METRICS-PROM16 | `PromqlExecutorTests.RankedBy_*` 和 `RankedQueries_SortBySamplesWhenGroupLabelSharesAColumnName` | 2026-11-30：本地及 154 Metrics 各 111/111，覆盖按组排序、原标签、Parquet、部分末桶、跨批次 rate、缺失标签和嵌套投影 |
| @METRICS-PROM17 | `PromqlExecutorTests.Rankings_PlaceNanAfterComparableSamples` | 2026-11-30：即时和范围的全局、by、without 排名验证 NaN 与正负无穷，纳入同一 111 项回归 |
| @METRICS-PROM18 | `PromqlExecutorTests.CanonicalSeries_PicksOneLatestSampleFromHotAndColdData`、`CanonicalSeries_AggregatesLogicalSeriesAfterSelection` 与 `CanonicalSeries_KeepsHistoricalDuplicateKeysDistinct` | 2026-11-30：本地及 154 Metrics 各 117/117，覆盖冷热时间戳、空值、历史兼容和计数、求和、排名 |
| @METRICS-PROM19 | `PromqlExecutorTests.CanonicalSeries_MergesRateExtremaAcrossRawLabelsAndBatches` | 2026-11-30：对照每窗口极值、实际尾桶及批次数，纳入同一 117 项回归 |
| @METRICS-PROM20 | `PromqlExecutorTests.RangeSeries_ReusesIdentityAcrossRawAliasesAndBatches` | 2026-11-30：基线及候选两条响应契约均通过，覆盖批次交界、历史原文本、标签大小写和请求隔离 |
| @METRICS-PROM21 | `PromqlExecutorTests.OffsetInstant_*`、`OffsetRange_*`、`OffsetBeforeSupportedDates_*` | 2026-11-30：基线复现 6 项。本地及 154 各 125/125，涵盖历史 UTC 天表、求值时间戳、跨批次及部分末桶、亚微秒边界和日期下界 |
| @METRICS-PROM22 | `PromqlExecutorTests.NestedBy_*` | 2026-11-30：基线 7 项失败、2 项兼容对照通过。候选本地及 154 各 134/134，覆盖五种聚合、三层嵌套、普通及原始标签计划组合、同名和大小写标签、空窗及尾桶 |
| @METRICS-PROM23 | `PromqlExecutorTests.NestedRange_*`、`NestedAggregate_ReturnsWideIntegerValuesAsPromqlSamples`、`OffsetRange_PreservesBatchBoundariesAndThePartialTail` | 2026-11-30：候选本地与 154 各 141/141。覆盖 131 桶逐点等价与 2 次查询、冷热、偏移、部分末桶、排名、整数和逐桶回退 |
| @METRICS-PROM24 | `PromqlExecutorTests.RangeSeries_ReusesProjectedLabelsWithoutChangingTheirIdentity` | 2026-11-30：两条输出契约在基线及候选均通过。本地与 154 各 143/143，覆盖单层和嵌套 by、批次交界、尾桶、大小写、缺失标签和空字符串及请求隔离 |
| @METRICS-PROM25 | `PromqlExecutorTests.ByGrouping_*` | 2026-11-30：基线四项失败，一条 JSON 转义兼容对照通过。候选本地和 154 各 148/148，覆盖冷热损坏标签、非字符串、指标名回退、等价转义及嵌套 by |
| @METRICS-PROM26 | `PromqlExecutorTests.LabelMatchers_CompareOnlyStringLabels`、`LabelMatchers_ReusesSourceNameAcrossMatchersOnTheSameLabel`、`LabelMatchers_ExactComparisonAcceptsEquivalentJsonEscapes`、`RateRange_MatchersRejectNonStringLabelsInColdAndHotSamples` | 2026-11-30：基线十二项失败，一条等价转义对照通过。候选本地和 154 各 161/161，覆盖四种匹配器、同名条件、缺失值、等价转义、正则与等值组合及冷热 rate |
| @METRICS-PROM27 | `PromqlExecutorTests.DuplicateLabels_*` | 2026-11-30：基线复现八项，without 对照通过。候选本地和 154 各 170/170，覆盖历史重复键、转义、非字符串、指标名、冷热 rate 与分组排名 |
| @METRICS-PROM28 | `PromqlExecutorTests.UngroupedAggregate_*` | 2026-11-30：基线七项失败，候选本地和 154 各 177/177，覆盖五种聚合、空 by、标签大小写与缺失、批次交界、尾桶和冷热 rate |
| @METRICS-PROM29 | `PromqlParserTests.DurationBoundaries_*`、`PromqlExecutorTests.DurationBoundaries_*` | 2026-11-30：基线十四项失败、六项精度与语法对照通过。候选本地和 154 各 197/197，覆盖小数与科学计数、TimeSpan 最大值及越界、无效 HTTP 步长和合法最大步长单桶 |
| @METRICS-PROM30 | `PromqlParserTests.Parse_InvalidTailOrNumericArgument_*`、`Parse_RankingCount_PreservesTruncation`、`PromqlExecutorTests.InvalidTailOrNumericArgument_*` | 2026-11-30 基线复现十六项，本地与 154 各通过 218/218。验证错误位置、排名数量边界、小数截断及即时与范围请求在访问 DuckDB 前返回 bad_data |
| @METRICS-PROM31 | `PromqlParserTests.StringLiteral_*`、`PromqlExecutorTests.StringLiteral_*` | 2026-11-30 首轮基线 28 项中复现 24 项，本地与 154 各通过 249/249。验证单双引号、反引号、Unicode 与字节转义、NUL 和非法输入未执行查询 |
| @METRICS-S1 | `ui/src/design-system/__tests__/charts.test.tsx`、`Chart.test.tsx` | 2026-11-18：全量前端 209/209，构建通过；指标页缩放的浏览器交互验收待完成 |
| @METRICS-GO1 | `go/cmd/sdata/prometheus_parity_test.go` | 2026-11-22：真实临时 DuckDB 定向通过，selector/aggregate=70、rate=0.5、bad_data 与面板毫秒精度；PromQL 仅对齐当前 C# 子集 |
| @METRICS-PROM9 | `PromqlExecutorTests.QueryRange_HttpKeepsSubsecondPointsDistinct`、`Query_HttpPreservesFractionalUnixSecondsAndStringValue` | 2026-11-30：基线复现 3 项，本地及 154 各 49/49。使用实际 HTTP、MVC JSON 与 DuckDB，覆盖毫秒步长、部分末桶及即时查询的小数秒 |
| @METRICS-PROM10 | `PromqlExecutorTests.QueryRange_HttpKeepsSubsecondPointsDistinct`、`Query_HttpPreservesFractionalUnixSecondsAndStringValue`、`Query_HttpRejectsInvalidTimesAsBadData` | 2026-11-30：基线复现 5 项，本地及 154 各 54/54。覆盖即时和范围的七位小数秒、RFC3339 对照及无效和越界时间 |
| @METRICS-SERIES1 | `MetricSeriesLabelsTests` | 2026-11-29 本地和 154 新增 9 项通过，连同已有回填和汇总回归各 22/22。实际 DI、SQLite、DuckDB 及 Parquet 验证冷热无标签合并、七种聚合、标签过滤、右边界和旧小时计数 |
| @METRICS-SERIES2 | `MetricSeriesLabelsTests.SeriesHandlerMatchesLiteralLabelsInHotRowsAndParquet` 与 `HourlyFiltersDistinguishAnEmptyLabelFromAMissingOrNullLabel` | 基线复现 3 项。本地和 154 各 29/29，覆盖冷热同桶、完整键、数字键和数组、四条件筛选、小时汇总及空值规则 |
| @METRICS-SERIES3 | `MetricSeriesLabelsTests.SeriesHandlerMergesEquivalentLabelObjectsBeforeAggregatingHotRowsAndParquet`、`HourlySeriesMergesEquivalentLabelObjectsUsingWeightedAverage`、`SeriesQueryPreservesLegacyLabelTextAndDistinguishesJsonValueTypes` | 基线复现 2 项，本地及 154 各 32/32。覆盖冷热标签键顺序、JSON 空白及转义、七种聚合、逐桶连续性、小时加权和历史标签类型 |
| @METRICS-SERIES4 | `MetricSeriesLabelsTests.SeriesHandlerMergesEquivalentLabelObjectsBeforeAggregatingHotRowsAndParquet` 和 `HourlySeriesMergesEquivalentLabelObjectsUsingWeightedAverage` | 本地及 154 各 32/32。同一查询覆盖两种分支，校验七种聚合的独立点及归并点、两小时汇总桶和过滤结果 |
