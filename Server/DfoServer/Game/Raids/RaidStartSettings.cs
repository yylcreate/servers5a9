using System.Collections.Immutable;
using DfoServer.GameWorld.Raids;

namespace DfoServer.Game.Raids;

// 所有攻坚队固定最低一人，PVF 仍提供类型、容量、阶段、费用和资源门禁。
internal sealed record RaidStartSettings
{
    public const int Minimum = 1;

    // 保留兼容既有 raid-start.json，读取到的旧值不参与开战。
    public int? StartMinimumOverride { get; init; }
    public bool AntonFormalEntryEnabled { get; init; }
    // 打开资源状态、正式奖励和本服秒制SET/RESERVE；不发送未知计时wire或随机孵化目标。
    public bool AntonPhaseProgressEnabled { get; init; }
    public bool AntonRejoinEnabled { get; init; }

    public RaidCatalog Apply(RaidCatalog catalog) =>
        new(catalog.Definitions.ToImmutableDictionary(row => row.Key,
            row => row.Value with { StartMinimum = Minimum }));
}
