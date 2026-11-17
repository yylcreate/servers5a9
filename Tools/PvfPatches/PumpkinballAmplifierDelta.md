# 南瓜球增幅活动资源差量

活动2522显示黑市NPC400001108“奇怪的增幅器”，原生角色包含商店400000099和`[new amplify]`。
服务端开关默认开启，GM可使用`event on/off/auto/schedule 2522`管理；关闭阻止新购买和机器增幅，保留已购道具及既有装备。

从仓库根使用PowerShell 7和匹配的PvfLib程序集生成差量：

```powershell
pwsh -NoProfile -File Tools/PvfPatches/New-PumpkinballAmplifierDelta.ps1 `
  -PvfPath '<最新累计Script.pvf>' `
  -PvfLibPath '<匹配的PvfLib.dll>' `
  -OutputDirectory '<不存在的输出目录>'
```

工具仅输出两个资源的raw和带修改前后单资源摘要的`manifest.json`：

- `etc/amplifyupgrade.etc`：仅将`new amplify max upgrade level by rarity`的epic上限7改为31。
- `itemshop/400000099_npc400001108_chn_event.shp`：增加旧碎片490013717对应的490013730、490013731、490013733商品页及材料显示；保留新版活动商品。

95级史诗防具、首饰、特殊装备资格以及原概率、费用、材料数量和失败处罚保持资源定义；调整上限不会提高成功率或取消毁装。
旧版和新版碎片490014159各自兑换对应商品，材料礼盒均产出未知的材料490013732；不合并同名物品ID，不重置既有限购。

累计owner须在届时最新资源上应用before守卫差量，再回读两项和非目标资源。
字符串索引必须在同一基底中重新解析或由合并工具重映射，不能直接将另一PVF基底的raw裸换进目标包。
客户端、服务端必须使用同一最终累计PVF；生成器不覆盖源PVF、不打包、不安装或部署。
已有上限31及完整旧版商品页可重复规划；未知上限、残缺商品集合及已存在输出目录均拒绝。

定向验证入口为`--selftest-tcp pumpkinball-amplifier,amplification-upgrade,amplification-options,gm-events,server-event-publication`。
`pumpkinball-amplifier`须传应用本差量后的当前累计候选，覆盖+30升31、31封顶、双版兑换、书资格、SQL回滚、活动版本和实际机器地图。
客户端仍需验收黑市NPC显示、商店页、增幅窗口上限及结果提示。
