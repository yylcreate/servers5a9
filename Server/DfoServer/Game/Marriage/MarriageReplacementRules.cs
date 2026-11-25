namespace DfoServer.Game.Marriage;

internal static class MarriageReplacementRules
{
    public static MarriageWeddingEnd End(MarriageRecord before, long now)
    {
        // 既有解除规则不返还共享资产；在分配规则明确前拒绝，不能在管理入口静默清空。
        if (before.Furniture.Count != 0 || before.Storage.Count != 0 || before.Tree is not null ||
            before.Members.Values.Any(member => member.CapsulesOwned != 0 || member.CapsulesPending != 0))
            throw new InvalidOperationException("原婚姻仍有婚房家具、夫妻树或胶囊资产，尚不能安全更换伴侣；本次未修改");
        return MarriageWeddingRules.EndRelationship(before, now);
    }
}
