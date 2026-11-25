# PvfLib

面向 .NET 10 的独立、只读 PVF 解析库。通过项目引用使用，不依赖 DfoServer、SQLite 或外部解析进程。支持 `nkpi`、`protected_nkpi` 两种归档布局，其中 `nkpi` 兼容 JP 带 guard 与无 guard 头；按签名、头字段及完整区段边界选择格式。包含文件索引、字符串池、分块读取、原始 token 和脚本文本查询。

## 代码分层

| 位置 | 职责 |
|---|---|
| [PvfArchive](PvfArchive.cs) | 公共读取入口、文件索引、缓存与资源生命周期 |
| [IO](IO) | 文件偏移读取、内存输入与路径归一化 |
| [Format](Format) | 格式编解码、解压边界和字符串池 |
| [Models](Models) | 文件元数据、原始 token、物品索引和装备/堆叠物品声明 |
| [Scripting](Scripting) | token 解码、文本展示、字段区间索引及 Section/Block/List 查询 |
| [Localization](Localization) | 类型 8 引用、STR 严格读取、语言登记与加载名单装配 |
| [Caching](Caching) | 按字节预算淘汰的 LRU 缓存；同键并发共享加载 |

库描述资源结构；装备槽位、物品准入、职业条件、价格计算及缺省策略属于服务端 [GameWorld](../../Server/DfoServer/GameWorld) 的各类 Catalog。职业、技能、任务和副本领域模型也在 GameWorld。库不依赖服务端模型，也不负责写回或打包 PVF。

## 使用

引用 [PvfLib.csproj](PvfLib.csproj)，所有公共类型位于 `PvfLib` 命名空间：

```csharp
using PvfLib;

using var archive = PvfArchive.Open("Data/Pvf/Script.pvf");
PvfToken[] tokens = archive.ReadTokens("equipment/equipment.lst");
string text = archive.ReadText("character/character.lst");
IReadOnlyDictionary<int, string> characters = PvfScript.List(text);
```

- `Files`、`FindFile`、`Contains` 查询归一化目录。路径忽略大小写、统一分隔符和相对段；越过归档根的路径会失败。同名归一化条目取首项。
- `ReadRaw` 返回调用方独占的字节数组；`ReadTokens` 返回完整的 5 字节记录序列，不丢弃未知类型。两者都不能修改内部缓存。
- `ReadText` 对 DataType 3 保持通用 UTF-16LE 解码，对 DataType 1 提供兼容文本展示，类型 8 按下述 STR 装配解析。浮点展示保留两位小数；类型 5/7 是引用占位，类型 9 等组合值不展开。需要精确数值或引用身份时必须使用 `ReadTokens`，不能从展示文本反推。
- `ResolveString` 按偏移读取字符串池。负值表示空字符串；窄字符串优先 UTF-8，无法解码时使用 GB18030；宽字符串使用 UTF-16LE。
- `ScanRawFiles` 按压缩块扫描，不把扫描产生的块填入常规读取缓存。回调中的读取函数按需解码并返回独立副本；读取错误向回调传播。读取函数应在当前回调内使用，长期保存会延长分块的存活时间。

`Open` 持有只读文件句柄，按偏移读取压缩内容；同一归档支持并发读取。所有 Catalog 及读取任务结束后，由归档 owner 调用 `Dispose`。不要与尚未完成的读取并发释放，也不要在归档打开期间改写源文件。服务端由应用入口管理该生命周期。

`OpenBytes` 复制输入并持有独立快照，适合合成测试和较小输入。格式解析检查表范围、字符串终止、文件范围、token 完整性及解压长度；当前单份归档及单块解压上限为 512 MiB。解析异常直接向调用方报告。

## STR 与类型 8 引用

类型 8 的整数是符号池编号，符号内容如 `<13::name_1>`，再按表号和精确 key 查找；整数本身不是 STR 表号。类型 6 永远是字面量，即使文字形似该引用也不展开。`ResolveString`、`ReadRaw` 和 `ReadTokens` 保持原语义，不替换符号、改写类型或固化译文。

每个归档默认使用 `n_string.lst` 和 `tagstringcache.etc` 的 `[list]` 装配表号。登记号不加减、不重排，名单第二列元数据保留；存在 STR 文件但不在加载名单的表不参与查询。使用 `PvfReadOptions.LocalizationRegistryPath` 可显式选择 `n_string_cnkr.lst` 等另一登记命名空间；不合并语言表、不跨表或跨归档兜底。`LocalizationLoadListPath` 可指定对应加载名单。

```csharp
PvfToken token = archive.ReadTokens("stackable/coin.stk")[1];
string display = archive.ResolveTokenString(token); // 原始 token Catalog 使用此入口
PvfStringResolution result = archive.ResolveLocalizedString(token.Value); // 仅用于类型 8 符号
PvfStringResolution entry = archive.LookupLocalizedString(13, "name_1");
IReadOnlyDictionary<int, PvfStringTableBinding> bindings = archive.LocalizedStringTables;
```

`ReadText` 自动在类型 8 的显示位置使用译文；物品等文本 Catalog 复用该入口。任务及宠物的原始 token Catalog 显式传入 `ResolveTokenString`，仍保留原始类型和数值；显示文字接受类型 6/8，条件枚举、索引路径等技术字段保持原合同。未装配 STR 的旧式独立 Parser 可保留原引用，不将其静默丢弃。

`PvfStringTable.Parse` 专门检查 DataType 3 STR 正文：UTF-16LE 偶数字节、合法码元、末尾恰好一个 UTF-16 NUL，无嵌入 NUL；可选 BOM 单独记录。按第一个 `>` 拆分，key 区分大小写且最多 40 个 UTF-16 码元，重复 key 拒绝；物理行预算 10536 个码元，包括换行和终止空间。空 value 是有效命中，首尾空白、后续 `>`、参数及控制标记原样保留。`Entries` 保留原始 value，查询时仅将字面 `\n` 展开为 CRLF，不解释其它 C 风格转义。通用 `ReadText` 的 DataType 3 解码不强加该 STR 契约。

登记、加载名单、文件格式和 key 缺失各有独立 `PvfStringResolutionStatus`。语义文本读取失败时保留原引用，非法符号用类型 8 占位表示；调用方可从 `LocalizationDiagnostics` 获取至多 128 条去重失败样本，并通过 `OmittedLocalizationDiagnostics` 查看超出容量的事件数。表按需独立读取，失败不被假报为命中；库不模仿客户端初始化失败后停止其余表的副作用。读取、查询和诊断均不写回 PVF，也不提供编辑器写入、intern 或编译接口。

## 物品模型与字段查询

- [PvfItemIndex](Models/PvfItemIndex.cs) 读取装备或堆叠物品列表，检查 ID、路径及资源类型。堆叠列表允许 ID 0；列表归属不取决于文件扩展名。资源身份不代表游戏中允许创建该物品实例。
- [EquipmentFile](Models/EquipmentFile.cs) 和 [StackableFile](Models/StackableFile.cs) 的 `Parse` 读取单份脚本的原始声明，保留类型参数和显式零值。缺失、重复或尚未支持的声明记入 `UnsupportedFields`，不补业务默认值；堆叠物品明确声明的单值价格、上限、等级若不是非负整数，解析失败。模型不会保留整个 token 数组。
- `StackableFile` 对全部形状完整的根级重复 `stackable type` 按客户端顺序取最后一次；`action usable place` 与 `action usable condition` 按资源顺序读取每段连续字符串，重复段追加；`usable world`重复段清空后取最后一段。缺席保留null，显式空保留空列表，非字符串结束当前段，不按数量添加拒绝；世界枚举与使用资格由GameWorld解释。装备世界读取复用`PvfDocument`父模板与显式覆盖。三类服务器限用标签`action usable server type`、`usable game server type`、`usable server type`仅作元数据，不因其值、空值或重复声明生成使用资格拒绝；其他字段的重复及格式检查保持原规则。`RecoveryConsumableFile`认可这三类公共声明的重复规则，重复冷却标量取最后完整值，重复 `total usable count` 仅接受相同的完整整数；其他字段维持原有重复拒绝规则。
- [PvfDocument](Scripting/PvfDocument.cs) 一次索引行首标签，`Has` / `Section` 按标签查找，`Block` 读取成对标签。标签忽略大小写，同名 Section 取首个声明，重复完整 Block 拒绝读取。它是字段视图，不是完整的嵌套语法树；精确数值与复杂引用仍应从原始 token 解释。
- `EquipmentFile.ReadScript` 返回合并导入后的 `PvfDocument`。导入路径相对 `equipment/`；子脚本优先，与导入标签的位置无关。父模板只补未声明字段，显式空字段、空块和零值均覆盖父模板。重复导入、循环、缺失或畸形引用直接失败。

```csharp
var declared = EquipmentFile.Parse(1, "equipment/example.equ",
    archive.ReadTokens("equipment/example.equ"), archive.ResolveString);
var effective = EquipmentFile.ReadScript(archive.ReadText, "equipment/example.equ");
string name = effective.Section("name");
var stackable = new PvfDocument(archive.ReadText("stackable/example.stk"));
```

原始声明用于资源检查，有效字段用于业务投影；不能把 `UnsupportedFields` 直接当作游戏准入条件。Catalog 缓存紧凑的声明或业务模板，字段视图在投影后即可释放，不为所有物品长期保留全文、字段索引或 token。服务端物品模板的同键首次请求共用解析，完成后移除在途记录；失败结果不进入模板缓存。

## 内存与缓存

文件模式只在打开时读取目录和字符串池，压缩内容按需读取。已知长度的块直接解压到最终数组；token 和文本从内部只读块解析，避免再次复制整份脚本。

文件索引以共享目录前缀和文件名组成键，条目直接保存在字典中；同名不同目录相互独立，规范化后的重复路径仍保留首项。查询使用字符串切片匹配目录和文件名，不为两段额外分配字符串。`Files` 保持首项在归档中的顺序，枚举时重建完整路径；全量枚举与调用方长期保存这些路径会产生额外分配，应按实际需要选择查询或扫描。释放归档时同时释放索引与字符串池。

[PvfReadOptions](PvfReadOptions.cs) 默认给解压块 64 MiB、文本 16 MiB、已解析 STR 表 128 MiB 的缓存预算。超预算按最近使用顺序淘汰；单项大于预算时仍正常读取，但不缓存。设置某项预算为 0 可关闭该缓存。STR 以完整表共享并发加载，登记及失败诊断归同一归档所有；释放归档时一并清理。预算按数组、文本或表条目大小估算，每项至少计 64 字节；`CachedChunkBytes`、`CachedTextBytes`、`CachedStringTableBytes` 可查看当前计量。

这些预算不是整个进程的内存上限：文件索引、字符串池、字典节点、调用方返回值、在途解码和 Catalog 另占内存。全量扫描还会建立分组及业务输出。不要为每个角色重新打开归档，也不要将全部文本或 token 再复制进无界缓存。

## 构建与验证

从仓库根目录执行：

```powershell
dotnet build Tools/PvfLib/PvfLib.csproj -c Release
dotnet run --project Tools/PvfLib.Tests -c Debug
```

[独立测试](../PvfLib.Tests)只引用 PvfLib，用合成输入覆盖格式、路径、token、文本、字段边界、物品声明、装备继承、损坏数据、缓存、并发及句柄生命周期，不需要实际 PVF。修改库后还须按[贡献指南](../../CONTRIBUTING.md#验证)运行服务端资源与 TCP 回归，确认 Catalog 和发布包集成。

真实资源验收仅由显式手动命令 `DfoServer --selftest-pvf-localization <Script.pvf>` 执行，不启动游戏服务或访问玩家库，检查实际物品、任务、宠物、技能 Catalog 和 NPC 文本名称，以及原始字节/token 不变；分别传入旧类型 6 和新类型 8 数据包执行，不能用合成输入通过代替真实资源兼容性。该入口不注册为 TCP 测试组，不加入默认检查、完整 `--selftest` 或 CI；枚举全部 TCP 组也不会执行它。默认合成测试完全在内存中构造输入，不要求提供 STR 结构的真实 PVF，普通资源读取继续兼容类型 6 字面量。

只读性能测量：

```powershell
dotnet run --project Tools/PvfLib.Tests -c Release -- --benchmark ./Script.pvf 5000
```

输出 JSON 行，依次记录打开归档、读取三个索引、枚举和选取文件、首次读取及重复读取指定数量的装备/堆叠脚本；包含耗时、分配量、GC 后保留的托管内存、进程提交量和累计工作集峰值。文件按路径排序选取，末行记录实际工作量与缓存用量。

对比须使用同一输入、工作量和 Release 配置，在独立进程中重复运行，记录全部样本并比较中位数。GC 在计时区间之外执行；操作系统文件缓存会影响结果，新进程不等于磁盘冷读。库基准不代表完整服务启动时间或玩家请求延迟。

### 显式文档读取诊断

`EquipmentFile.ReadScript` 保持原两参数入口。`ReadScriptProfiled` 使用同一导入解析核心，额外报告每份根/导入文档的读取、索引时间与当前线程分配；`PvfDocumentReader.ReadProfiled` 提供同样的单文档测量。回调失败不改变返回结果或原异常，导入校验和覆盖顺序不变。普通入口不采时、不调用分配计数器；诊断不读取或输出资源正文，不缓存文档。
