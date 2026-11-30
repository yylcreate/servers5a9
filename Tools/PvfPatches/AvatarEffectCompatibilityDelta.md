# 2.2.6 装扮特效 PVF 兼容差量

95JP 2.2.6 的两张觉醒演出表只登记本地 ANI 替换。28 件装扮残留高版本 BK2 视频替换编号，相关编号和视频均未随 2.2.6 提供。差量移除这 28 条悬空替换，让这些装扮使用角色的普通觉醒演出。杀生丸上衣是 401500520，原替换编号为 10002。杀生丸八件套的 50104 → 181 特效链及 24 条可用的 ANI 替换继续有效。

夜阑和拂晓真武天尊共四件男格斗家装扮带有未登记的套装特效编号 20094 或 20108。差量移除这四处字段。活动表中男格斗家 7/2/82 改用同转职 7/2/41 的现有活动 ANI，两条记录原本共用普通觉醒 ANI。男圣职者 4/2/245 的最后一个动画帧引用图帧 24，沿用前一张图并保持 55 毫秒时长。

## 从正式 2.2.6 基底重放

从仓库根运行。将 $inputPvf 替换成保留的正式 2.2.6 Script.pvf 路径，将输出设在独立目录。差量绑定两套字符串池和 34 个目标成员的前值，后续累计基底需要核对源字段后重新定点生成差量。

```powershell
dotnet build servers5a9/Tools/PvfAudit/PvfAudit.csproj -c Release
$tool = 'servers5a9/Tools/PvfAudit/bin/Release/net10.0/PvfAudit.dll'
$plan = 'servers5a9/Tools/PvfPatches/AvatarEffectCompatibilityDelta.json'
dotnet $tool apply $inputPvf $candidateDir $plan
dotnet $tool compare $inputPvf $comparisonDir (Join-Path $candidateDir 'Script.fixed.pvf') (Join-Path $candidateDir 'applied-plan.json')
```

全包逐成员比对 1,647,148 项，恰有 34 个成员按清单变化。复扫 708 张图片和 16,983 个图帧引用，缺失及越界均为零。客户端与服务端使用同一候选。玩家闪退的具体技能及调用栈尚未取得，实机表现由对应复现确认。
