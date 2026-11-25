# 撤销新增职业BUFF套装动画

2026-11-18，用户正式取舍第14项：撤销新增职业BUFF技能触发的套装动画，保留原生职业BUFF、真实装备属性、第12项常规效果、第13项移动效果和第15项齐套变身。全覆盖皮肤及粉鬼手停止续查、保留现状，不属于本差量。

本工具只生成和核对显式清单，不打开PVF、不启动游戏、不部署，也不构建DLL。输入必须是整合owner允许的累计基底上定点读取的实际记录；已有阶段包和玩家现场不能原地回写。

## 精确范围

- 撤销52组：原50组`50109–50158`，以及爆炎金虎`50214`、青丘云狐`50215`。
- 撤销其52个动画APD `30002–30053`；删除只允许这52个专用触发EQU及52个专用APD，共104路径，不含任何玩家穿戴物品。
- 416件原装扮与36件内部模板各去掉一个两token的第14项引用；另18件枪剑内部模板保持原始字节。54件模板均核查，不改变variation或第15项匹配关系。
- 精确剥离`etc/equipmenteffectset.etc`与`appendage/appendage.lst`中的对应注册，其余注册保留，共454处替换、104处删除、零追加。
- 保留后补两套移动set `50216/50217`、additional `275/276`，以及枪剑`1014/1044/40060`；不将移动reference改写成新的primary。
- 保留`30000/30001`原生Monster/Disaster节点、69个宝珠显示APD、神器克隆武器3%、克隆皮肤和所有其他属性。`30000/30001`不是本批新增套装APD。
- ANI/ALS/IMG/NPK可能共享，保持原样。撤销其加载入口与专用触发节点，不按名字或独占调用消失推定资源可整包删除。

## 输入与使用

`--boundary`为审定路径、原部件和内部模板来源映射；`--before`为包含token、单文件原始摘要和`raw_base64`的实际定点回读。`--initial-plan`与`--extra-plan`是两次原始生产计划，用来确认专用节点未混入后续真实属性。

```powershell
python Tools/PvfPatches/Remove-AvatarBuffVisualDelta.py prepare `
  --boundary '<boundary.json>' --before '<before.jsonl>' `
  --initial-plan '<50组原生产计划.jsonl>' --extra-plan '<后补两套原生产计划.jsonl>' `
  --out '<不存在的差量目录>'
```

生成`plan.jsonl`、104路径删除清单及逐路径before守卫、成员变更记录和准备收据。实际pack必须由只允许完整454替换及104删除的隔离工具执行，并要求每个目标原始摘要一致。全部替换载荷从同一基底原始5字节token中精确剪除目标段；不重新编码字符串、不新增字符串、不改变保留token。

生产后，用完全相同目标定点读回，执行：

```powershell
python Tools/PvfPatches/Remove-AvatarBuffVisualDelta.py verify `
  --boundary '<boundary.json>' --before '<before.jsonl>' `
  --after '<candidate-readback.jsonl>' --out '<同一差量目录>'
```

验证删除节点缺失、454个载荷逐raw一致、非目标读回逐raw不变、全部其他注册保留，以及目标引用清零。另核装备索引：452件成员仍注册，104个专用节点原本未作为库存装备注册。

重复应用同一原始差量应在原始载荷/删除节点守卫阶段明确拒绝，不生成第二份候选；不能跳过守卫或静默对不明基底续改。游戏QA与最终累计交付由对应owner负责；定点与缓存审计不等于全PVF引用扫描或游戏验收。
