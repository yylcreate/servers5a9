# 神器进图变身内部模板撤除

`Remove-ArtifactDisplayDelta.py` 生成并核验最小资源差量：仅替换 `equipment/equipment.lst`，去掉内部编号 `497900001` 至 `497900054` 的54对注册，并删除 `equipment/95jp_runtime_artifact/` 下对应54个模板。无新增定义。

真实装扮、礼包奖励、职业BUFF套装动画的全部52组、常规及移动效果保持。不得以旧职业BUFF撤销候选为输入；其差量不适用于当前保留动画的合同。ANI、ALS、IMG、NPK及其他注册表均不写入。内部编号在服务端的资产创建和流通拒绝规则继续保留。

输入为从最终累计候选定点导出的 JSONL。每行使用 `path`、`data_type`、`expected_before_sha256`、`tokens`，索引和待删模板必须带 `raw_base64`；额外保护路径可使用实际回读摘要。计划保留原始索引token字节，仅剪切指定编号与路径同时匹配的注册对，拒绝缺项、重复绑定和原始摘要不符。

```powershell
python Tools/PvfPatches/Remove-ArtifactDisplayDelta.py prepare --before <before.jsonl> --out <new-delta-directory>
python Tools/PvfPatches/Remove-ArtifactDisplayDelta.py verify --before <before.jsonl> --after <candidate-readback.jsonl> --out <delta-directory>
```

准备命令输出单行替换计划、54条删除路径、逐条删除前摘要守卫和保护范围。实际打包须使用支持这两类守卫的精确白名单工具，拒绝额外写入、追加和删除。脚本不覆盖PVF、不部署，也不操作玩家数据。

成品回读使用完全相同的目标集合，存在的路径必须携带原始字节，核验摘要、类型及索引的精确剪切结果；54个模板必须缺失。收据分别记录改前可重算原始字节和仅有实际摘要的路径数，不能把摘要缓存称为新读取的原始字节。禁止计算整包PVF哈希。

资源撤除必须与客户端取消神器进图变身的生产链配套交付；仅删除模板不能证明旧客户端钩子已停用。此工具及离线回读不代表游戏实机验收。
