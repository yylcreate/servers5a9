# PVFUtility 2.5 的 95JP 编码补丁

对用户提供的 pvfUtility2026 全兼容 v2.5 单文件程序生成兼容补丁。工具本体与反编译源码不入库；这里只保留自编补丁器与封装脚本，不修改服务端、客户端和 PVF。

## 适用基线

- 原 EXE：178086283 字节，SHA256 `02cc02344526fce796611b86ac79c489179b1b9c28f87b501f6cca59f7a9f0dc`。
- 内含 PvfCode.Services.dll：559616 字节，SHA256 `03e598e989033d227ebd042613f4b67648f646b5df4e881aca95767a6422eddf`。
- .NET 10 单文件格式，清单主版本 6。补丁只适配此基线，不自动寻找其他程序的同名方法。

## 修改范围

新版 nkpi 字符串池的枚举和按偏移读取两条窄字符串路径，统一为严格 UTF-8 优先、失败时 GB18030 回退，与本项目 PvfLib 一致。原始窄池字节、Unicode 池、索引和写包算法保留。已有错误文字不猜测恢复。

补丁器向原类型添加两个独立的 BCL 解码方法并替换两处调用。保存后重开归档时，在后台名称索引启动前统一刷新文件身份、清除旧代内容缓存；移除原来晚于后台索引启动的重复刷新。下次读取按新表惰性加载，防止复制或再次编辑时把旧字符串编号写到新表中。

`repack_bundle.py` 将修改程序集以原有的 raw-deflate 形式写入单文件，重建清单并逐条核对其余 727 项内容不变。不能把未对齐的非压缩程序集直接追加到 EXE；这会让从单文件直接映射的 CLR 方法体失效，表现为 InvalidProgramException 或 BadImageFormatException。

## 重现

依赖 .NET 10 SDK、Python 3、ILSpy 命令行与其 Mono.Cecil.dll。以下命令在本目录执行，所有输出指向新的任务目录：

```powershell
ilspycmd -d -o ORIGINAL_BUNDLE INPUT_EXE
dotnet build patcher/Patcher.csproj -c Release -p:CecilPath=ABSOLUTE_MONO_CECIL_DLL
dotnet patcher/bin/Release/net10.0/Patcher.dll ORIGINAL_BUNDLE/PvfCode.Services.dll PATCHED_SERVICES_DLL
python repack_bundle.py INPUT_EXE PATCHED_SERVICES_DLL OUTPUT_EXE
dotnet run --project regression/Regression.csproj -c Release -- PATCHED_BUNDLE_DIRECTORY NEW_TEST_OUTPUT
```

封装脚本拒绝覆盖已有输出并生成同名 receipt.json。发布完整工具时，使用原程序的 Defaults、Resources 与 7z64.dll，初始 Options 取 Defaults/Options；不分发浏览器缓存、个人登录信息或游戏 PVF。

## 已完成验证

现场 95JP PVF 的 3065566 条池记录：原程序 160727 条与 PvfLib 不同，修正版为零差异。修改多语文字和百分号后另存、回读，1638598 份资源只有指定的一份改变，其余逐字节保持；原窄池与宽池前缀保持。20 份原脚本反编译再编译保持原始 token。未改内容另存完全一致，真实界面保存也保持一致。修正封装后，完整 EXE 可启动并载入整包；这不同于仅用独立 DLL 的验证。

保存后缓存回归通过编辑器实际的 ImportNewFile、MoveFile、SaveFileText、SavePvfPack 调用链创建合成归档。81 项检查覆盖原始编号 1/2/3、新增 4–9、独立动画路径、被动对象编号、重复引用、LST 编号映射、复制、连续保存、重开及再次修改编号。修正前的 49 项检查有 9 处名称/路径串引用；数值 1/2/3 全变 3 的具体表现未在该样本中复现。回归不需要游戏 PVF，不启动编辑器窗口，也不读取玩家数据。
