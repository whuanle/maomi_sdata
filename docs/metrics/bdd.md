# metrics — BDD

> 关联：sdd（T900 补齐） · tdd（T900 补齐） · sop（T900 补齐）

Feature: 指标查询

  @METRICS-GO1 @auto:e2e
  Scenario: Go 兼容查询返回真实指标而非固定空结果
    Given 登录用户已摄取两个时间点的计数器样本
    When 执行选择器、标签聚合、窗口速率和仪表盘预览
    Then 返回原协议序列与正确数值且面板保留毫秒时间精度

  @METRICS-PROM9 @auto:xunit
  Scenario: PromQL 响应保留亚秒时间戳
    Given 同一秒内有多个分桶，或者即时查询的样本时间带有秒的小数部分
    When 返回范围查询或即时查询结果
    Then 每个样本返回原有时间精度，范围中不同时间的分桶仍可区分
    And 样本值沿用独立的字符串字段

  @METRICS-PROM10 @auto:xunit
  Scenario: PromQL 解析等价的亚秒时间输入
    Given 同一查询时刻用 RFC3339 或带小数的 Unix 秒表示
    When 执行即时查询或按亚秒起止时间查询范围
    Then 查询按原有亚秒精度取样，不同时间格式得到等价的查询边界
    And 无法解析或超出支持范围的时间返回参数错误

  @METRICS-SEARCH1 @auto:xunit
  Scenario: 统一查询 DSL 分桶聚合（POST /api/metrics/search）
    When 提交 range + bucket.step=1h avg(value) 与 labels.host 标签过滤
    Then 返回 bucket/avg 列式结果，json_extract_string(labels,...) 提取标签

  @METRICS-SEARCH2 @auto:xunit
  Scenario: 区间内无数据表短路
    When 查询远早于建库的区间
    Then 返回空行、列名为 metrics 物理列、TablesScanned=0

  @METRICS-SERIES1 @auto:xunit
  Scenario: 同一无标签序列在每个桶只返回一个点
    Given 热数据和冷归档中都存在同一指标的无标签样本
    When 查询指标序列并指定聚合方式
    Then 历史空标签和空对象标签合并成同一序列
    And 时间桶使用所有样本聚合，取最后值时比较原始时间戳
    And 按标签查询时只返回命中标签的序列

  @METRICS-SERIES2 @auto:xunit
  Scenario: 序列查询按完整标签键匹配
    Given 热表、冷归档或小时汇总保存了特殊字符或纯数字的标签键
    When 按完整键筛选并追加其他标签条件
    Then 返回同时满足全部条件的序列，嵌套字段与数组元素不命中
    And 空字符串值只命中实际存在的空字符串标签

  @METRICS-SERIES3 @auto:xunit
  Scenario: 同一组顶层标签跨冷热来源合并为一个序列
    Given 热表、冷归档或小时汇总用不同属性顺序保存了同一组标签
    When 按指标名、标签和时间范围查询序列
    Then 每个时间桶对同一组标签只返回一个值
    And 小时平均值按样本数加权，明细 p95 使用所有原始样本
    And 标签值和 JSON 类型不同的序列保持独立

  @METRICS-SERIES4 @auto:xunit
  Scenario: 同一次查询可同时返回独立序列和需归并的序列
    Given 查询范围内同时有使用一种标签写法和使用多种等价写法的序列
    When 查询明细序列，或把小时汇总按两个小时分桶
    Then 两类序列的样本都进入各自的聚合，独立序列保留标签原文
    And 归并序列在每个时间桶只返回一个点

  @METRICS-PROM1 @auto:xunit
  Scenario: PromQL rate 端到端（Prometheus 兼容）
    Given counter 三样本 (100,200,400) 跨 300 秒写入 metrics 天表
    When GET /api/v1/query?query=rate(http_server_requests_total[5m])
    Then 每序列返回 (max-min)/300s ≈ 1.0/s 的 vector 结果，metric 标签含 __name__ 与 service

  @METRICS-PROM2 @auto:xunit
  Scenario: PromQL 聚合与 topk
    When 执行 sum by (service) (cpu_usage) 与 topk(2, mem_used)
    Then sum 按 service 标签分组合并为每服务单序列；topk 按值降序截断前 2

  @METRICS-PROM3 @auto:xunit
  Scenario: query_range matrix 与错误表达式
    When GET /api/v1/query_range（step=10s）查询含三个 host 序列的表达式
    Then 返回 matrix（每序列独立 values 数组，单点数据仅落一个桶）
    When 表达式非法（如 "sum("）
    Then 返回 status=error、errorType=bad_data、中文错误消息（Prometheus 形状）

  @METRICS-PROM4 @auto:xunit
  Scenario: PromQL 匹配器按完整标签值筛选
    Given 指标包含缺失、显式空和多个带前缀或后缀的标签值
    When 使用四种标签匹配器执行即时或区间查询
    Then 缺失标签参与空字符串匹配，正则覆盖完整值
    And 同名标签的多个条件同时生效，范围查询保留命中序列的每个桶

  @METRICS-PROM5 @auto:xunit
  Scenario: PromQL 范围查询按完整标签集合归入已有序列
    Given 同一序列在不同时间桶的标签属性顺序不同，另有大小写、空值或标签集合不同的序列
    When 执行 PromQL 范围查询
    Then 标签集合相同的点进入同一条序列，各点保留原时间桶
    And 序列按第一次出现的顺序返回

  @METRICS-PROM6 @auto:xunit
  Scenario: PromQL 普通范围选择器按批次读取时间桶
    Given 查询跨 UTC 午夜，包含热表、Parquet 冷数据、空桶和最后一个部分桶
    When 执行普通范围选择器，或请求超过一个批次的桶数
    Then 每桶使用半开区间并取最后一个样本，空桶保持缺失
    And 批次交界的桶值和时间戳保持连续，最后一个点使用实际结束时间

  @METRICS-PROM7 @auto:xunit
  Scenario: PromQL 范围排名逐桶选择前 K 或后 K
    Given 各桶的序列排名不同，且可能存在并列和末尾部分桶
    When 对普通选择器执行 topk 或 bottomk
    Then 每桶按样本数值独立排名并返回至多 K 个点
    And 名为 value 或 bucket 的投影标签不影响数值排名或时间桶

  @METRICS-PROM8 @auto:xunit
  Scenario: PromQL rate 批量计算重叠或间隔采样的回看窗口
    Given 直接对指标指定正回看时长，查询起点后有跨日冷热样本、空窗口和部分末桶
    When 执行多桶 rate，或查询范围跨过一个批次
    Then 每个窗口仅统计请求起点及之后且早于窗口结束的样本
    And 窗口左边界参与计算，空窗口不返回点，部分末桶使用实际结束时间
    And 每个序列在一个窗口返回一个速率点，跨批次仍读取所需的回看样本

  @METRICS-PROM11 @auto:xunit
  Scenario: PromQL 不指定分组时合并全部序列
    Given 一个指标有多个标签不同的序列，查询区间包含有数据和无数据的时间桶
    When 对指标执行不指定分组的聚合
    Then 即时查询返回一个无标签的聚合值，范围查询在每个有数据的桶返回一个值
    And 空桶保持缺失，空的即时查询也返回空结果

  @METRICS-PROM12 @auto:xunit
  Scenario: PromQL 范围聚合分别计算每个桶的序列样本
    Given 需要聚合跨日冷热数据或跨批次的速率窗口
    When 对指标选择器或速率结果执行范围聚合
    Then 普通选择器先为每条序列取桶末样本，速率先为每条序列计算所在窗口
    And 聚合只比较同一桶的结果，保留分组标签和实际桶结束时间

  @METRICS-PROM13 @auto:xunit
  Scenario: PromQL 聚合保留与存储字段同名的分组标签
    Given 序列同时有 name、labels、__name__ 标签，labels 的值可以是普通字符串或 JSON 文本
    When 按这些标签做普通聚合或排名
    Then 即时和范围结果保留三个独立标签及其原始字符串值
    And 聚合值、时间和分组身份各自保留

  @METRICS-PROM14 @auto:xunit
  Scenario: PromQL without 按剩余标签归并序列
    Given 输入序列的排除标签不同，剩余标签相同或不同，标签属性顺序也可能不同
    When 执行带 without 的普通聚合
    Then 每个时间桶按剩余标签归并，只返回组内聚合值和保留的标签
    And 历史无效标签当作空对象，重复键沿用最后一个字符串值

  @METRICS-PROM15 @auto:xunit
  Scenario: PromQL without 在每组内独立排名
    Given 输入包含多个保留标签组，每组有多个候选序列
    When 对范围或即时查询执行带 without 的排名
    Then 每组独立选出前 K 或后 K，入选序列保留原标签和指标名

  @METRICS-PROM16 @auto:xunit
  Scenario: PromQL by 按指定标签为每个桶独立排名
    Given 多个服务或地域各有候选序列，查询包含冷热数据、部分尾桶或跨批次的速率窗口
    When 执行带 by 的即时或范围排名
    Then 每个桶内的各组独立选出至多 K 个，返回入选序列的原标签
    And 缺失、非字符串和不可读分组键统一按缺失值处理

  @METRICS-PROM17 @auto:xunit
  Scenario: PromQL 排名优先保留可比较的样本
    Given 同一组存在 NaN、正无穷和负无穷
    When 选取前 K 或后 K 个序列
    Then NaN 排在所有可比较值之后，无穷值按数值顺序参与排名

  @METRICS-PROM18 @auto:xunit
  Scenario: PromQL 按逻辑标签集合选择最新样本
    Given 同一指标的冷热样本拥有相同标签，JSON 属性顺序不同
    When 查询即时值、范围桶或对选择器做聚合
    Then 同一序列每桶只保留最近的非空样本
    And 计数、求和和排名使用归并后的序列

  @METRICS-PROM19 @auto:xunit
  Scenario: PromQL rate 在回看窗口内合并等价标签
    Given 同一序列的最高值和最低值来自两个标签属性顺序不同的样本
    When 执行即时或跨批次的范围 rate
    Then 每个有样本的窗口使用整个逻辑序列的极值计算一个速率
    And 部分末桶使用实际结束时间

  @METRICS-PROM20 @auto:xunit
  Scenario: PromQL 范围回复跨批次复用同一序列
    Given 相同标签的序列出现在多个查询批次，历史文本也可能解析为同一组标签
    When 返回范围查询或范围排名
    Then 所有点按时间归入同一序列，标签大小写仍可区分
    And 每次查询构建独立结果

  @METRICS-PROM21 @auto:xunit
  Scenario: PromQL offset 读取历史区间并保留求值时间
    Given 请求区间与前一天的 UTC 天表保存不同的值，偏移后的范围跨日和查询批次
    When 执行带 offset 的即时选择器、范围选择器或聚合 rate
    Then 按偏移后的样本区间解析存储和读取半开窗口，返回点使用原请求的时间轴
    And 亚微秒边界走逐桶求值，偏移越过支持的日期下界返回 bad_data 对应错误

  @METRICS-PROM22 @auto:xunit
  Scenario: PromQL 嵌套 by 按内层保留的标签聚合
    Given 内层聚合投影标签列，其中可包含与 SQL 列同名的标签及大小写不同的标签名
    When 外层 sum、avg、min、max 或 count 按这些标签执行聚合
    Then 外层使用内层输出的标签和值，已丢弃和缺失的标签不再出现在响应
    And 即时和范围查询保留标签原名，空窗不返回虚构的序列

  @METRICS-PROM23 @auto:xunit
  Scenario: 嵌套 PromQL 范围查询逐层保留分桶
    Given 指标样本包含跨 UTC 日的冷热来源、偏移、空桶和部分末桶
    When 对可分批的选择器或 rate 叠加分组、归约或排名
    Then 各层按同一桶号独立计算，131 个桶只执行两次 DuckDB 查询，结果逐点与逐桶路径一致
    And 不符合精度要求或未指定 rate 回看窗口的请求沿用逐桶路径
    And 对 count 等整数结果继续求和时，即时和范围接口都返回可用数值

  @METRICS-PROM24 @auto:xunit
  Scenario: PromQL 范围分组跨批次复用响应序列
    Given 同一组投影标签跨多个时间桶重复出现，另有仅大小写或缺失标签不同的组
    When 返回单层或嵌套 by 的范围查询结果
    Then 各点按首次出现顺序归入对应序列，标签为空和缺失保持可区分
    And 多次请求分别持有各自的标签和点

  @METRICS-PROM25 @auto:xunit
  Scenario: PromQL by 聚合可读取带历史异常标签的指标
    Given 热表或冷 Parquet 含损坏的标签 JSON、非对象或非字符串标签
    When 执行即时、范围或嵌套 by 分组
    Then 样本仍参与计算，缺失与不可读标签不产生虚构的分组键，合法字符串和空字符串保留
    And 指定 __name__ 时优先使用有效字符串标签，其次使用样本源指标名
    And 同一字符串的不同 JSON 转义方式归为同一组

  @METRICS-PROM26 @auto:xunit
  Scenario: PromQL 标签匹配仅比较实际字符串
    Given 冷热数据含数字、布尔、对象、数组、无效 JSON 及同文本字符串标签
    When 即时、范围或 rate 查询使用相等、不等或正则匹配器
    Then 非字符串和不可读标签作为缺失值匹配，合法字符串按原文本匹配
    And 同一标签上的多个条件分别生效，缺失的 __name__ 回落到源指标名
    And 等价 JSON 转义对字面量匹配无影响

  @METRICS-PROM27 @auto:xunit
  Scenario: 历史重复标签键在 PromQL 各路径中使用同一个字符串值
    Given 热表或冷 Parquet 的标签对象按顺序含同名键、不同 JSON 转义和非字符串值
    When 执行标签筛选、rate、by 聚合或分组排名
    Then 每个键使用最后一个字符串值，响应标签与筛选和分组一致
    And 有效字符串后的非字符串不覆盖它，重复键原始数据继续保留原序列身份

  @METRICS-PROM28 @auto:xunit
  Scenario: PromQL 无分组外层聚合读取真正的数值列
    Given 内层聚合投影与 value 或 bucket 同名的标签，且部分序列缺少该标签
    When 对内层结果做无分组或空 by 的即时及范围聚合
    Then 各聚合使用内层数值列，count 包含数值存在且缺少该标签的序列
    And 冷热 rate、空桶及部分末桶保持原有时间语义

  @METRICS-PROM29 @auto:xunit
  Scenario: PromQL 时长和 HTTP 步长按 tick 边界校验
    Given 即时或范围请求包含小数、科学计数、极大值或格式错误的时长
    When 解析 offset、rate 窗口或 step
    Then 范围内的值按十进制转换为 tick，非法或溢出输入返回 bad_data
    And 不合法的请求不执行 DuckDB 查询，合法步长大于整个区间时只计算一个以请求终点为上界的桶

  @METRICS-PROM30 @auto:xunit
  Scenario: PromQL 拒绝多余内容和非法聚合参数
    Given 指标有可查询的采样值
    When 即时或范围表达式在合法前缀后附带多余内容，或写入非法数值和不受支持的聚合数量
    Then 返回带位置的 bad_data，并在访问指标存储前拒绝请求

  @METRICS-PROM31 @auto:xunit
  Scenario: PromQL 标签匹配保留转义后的值
    Given 指标有包含换行、反斜杠、Unicode 和 NUL 的标签值
    When 使用普通引号转义或反引号原样匹配这些标签
    Then 等值与正则匹配使用正确的字面量，非法转义返回带位置的 bad_data

  @METRICS-S1 @manual
  Scenario: 指标曲线统一展示
    Given 查询返回多组标签的指标序列
    When 查看指标曲线
    Then 使用统一图例与提示框，缺失点保留缺口并提供时间缩放
