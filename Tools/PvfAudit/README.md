# PVF 离线取证与已审阅差量

工具读取 `PvfLib` 支持的格式，写包只接受 `protected_nkpi`。不计算整份 PVF 摘要；台账中的 SHA256 仅针对单资源、工具和独立字符串缓冲。工具不部署运行文件。

从仓库根构建：

```powershell
dotnet build Tools/PvfAudit/PvfAudit.csproj -c Release
$tool = 'Tools/PvfAudit/bin/Release/net10.0/PvfAudit.dll'
dotnet $tool dump INPUT OUTPUT PATH 'prefix/' '@path-list.txt'
dotnet $tool scan INPUT OUTPUT
dotnet $tool encoding-scan INPUT NEW_ENCODING_AUDIT_DIRECTORY
dotnet $tool pools INPUT OUTPUT
dotnet $tool catalog INPUT OUTPUT 'REGEX'
dotnet $tool token-find INPUT OUTPUT INTERNAL_PATH ID...
python Tools/PvfAudit/PreparePlan.py DUMP REVIEWED_ACTIONS OUTPUT_PLAN
python Tools/PvfAudit/Prepare-EncodingPlan.py ENCODING_AUDIT_DIRECTORY OUTPUT_PLAN
dotnet $tool apply INPUT NEW_OUTPUT_DIRECTORY PLAN
dotnet $tool compare INPUT NEW_AUDIT_DIRECTORY CANDIDATE APPLIED_PLAN
dotnet $tool verify-encoding INPUT NEW_AUDIT_DIRECTORY CANDIDATE APPLIED_PLAN
dotnet $tool selftest NEW_TEST_DIRECTORY
python Tools/PvfAudit/Test-AuditDelta.py DLL INPUT CANDIDATE APPLIED_PLAN NEW_TEST_DIRECTORY
```

`dump` 导出原始资源、逐token JSON、字符串原始字节及严格编码对照。文本仅供展示，不能据此重建浮点数和特殊token。`scan` 全量读取资源，检查长度、完整token及字符串引用，并记录 `.equ/.stk` 通用解析器诊断；诊断不代表客户端功能损坏。字符串池取证使用反射读取只读库的当前实现，库私有布局变化后须重新审查工具。

`PreparePlan.py` 只转换逐项审阅的明确位置操作，不自行判断哪些资源有错。支持删除、复用同文件已有标签、修改明确整数、把严格往返可恢复的 GB18030 显示字符串转成 Unicode 引用。原字节必须不是有效 UTF-8，不能含已损坏的替代字符；不猜测名称。审阅清单、raw、实际输入均留在资源任务目录，不进入 Git。

`encoding-scan` 检查所有脚本的类型3/6字符串引用，以及类型3全文资源的严格 UTF-16 解码。窄字符串只有在严格 UTF-8 失败、严格 GB18030 解码及逐字节回编码一致、与库的回退解码相同且不含 U+FFFD 时，才列为可恢复项；自动计划仅处理类型6。输出 `eligible.jsonl`、`unresolved.jsonl`、`placeholder-names.jsonl` 和 `summary.json`。`Prepare-EncodingPlan.py` 将可恢复项转成绑定资源前值及字符串池的差量，应用前应审阅字段分布，不能把编码可恢复等同于资源业务有效。

`name_数字` 是原始占位文本，单独登记而不自动命名、翻译或删除。占位名称不能证明资源废弃；恢复真实名称需要匹配版本的字典、资源或明确的命名依据。合法 Unicode 中已存储的错误文字、双重转码及语义错误也不能仅靠严格解码排除，编码扫描通过不代表所有名称和玩法正确。

`apply` 核对字符串池身份、资源前值摘要、依赖路径、token范围和重复路径；未知布局或冲突拒绝。写包保留原路径/目录身份、HASH、原 ANSI 记录、名称区尾部、无关压缩组，Unicode池只追加，原偏移保持。新增字符串先复用已有宽字符串。每项变化保留前后raw及摘要，候选创建后重开回读。输出目录必须不存在；使用生成的 `applied-plan.json` 对候选重复运行时产生零修改收据。

组内资源按各自原范围读取，零长度资源允许位于已有资源范围内；非零重叠资源独立落盘并更新目录偏移，避免修改别名时连带改变其他资源。原范围仍须在组边界内；重叠拆分数量与样本写入打包收据。`selftest` 使用合成归档验证资源增长、共享前缀、部分重叠、零长度资源及无关压缩组保持，不读取实际 PVF。

差量中的原始字符串引用绑定其输入池。不同编辑器重建字符串池后必须重新提取、审阅并生成计划，不能跨包照搬raw或放宽前值检查。工具不会执行三方语义合并；旧修复已在新包中时应登记“已包含”。

`compare` 逐条比较完整资源集合，只有清单资源允许改变；同时核对目录身份、HASH、原池前缀、ANSI压缩记录、名称尾部和所有无关压缩组的字节。配合候选全量 `scan` 使用，不以重包成功代替完整保持验证。`Test-AuditDelta.py` 覆盖幂等、输出保护、池/资源冲突、缺依赖、token越界、重复目标及未知格式拒绝；只写新测试目录。

`verify-encoding` 独立比较编码差量的全部资源：长度、token数量/类型/顺序、非字符串值位模式保持，仅允许类型6的窄池引用转宽池引用；原字节须严格 GB18030 往返，转换前后实际文字须完全相同。该入口只用于纯编码差量，不接受包含结构或数值修正的混合清单。

`Verify-ReviewedDelta.py TASK_ROOT OUTPUT_JSON` 针对本轮任务目录核对42份结构候选退出、21件魔兽物品所有语义token保持，以及安徒恩门票只替换一种材料；它验证资源合同，不代替购买扣费、进图或客户端显示验收。无关玩法尚未支持的规则不能通过清理结构标签推断为可用。
