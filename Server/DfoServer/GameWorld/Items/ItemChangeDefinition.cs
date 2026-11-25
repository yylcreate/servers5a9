using System.Collections.Frozen;
using System.Collections.Immutable;
using PvfLib;
using PvfLib.Scripting;

namespace DfoServer.GameWorld.Items;

internal readonly record struct ItemChangeCandidate(int ItemId, int Weight);

internal sealed record ItemChangePool(ImmutableArray<ItemChangeCandidate> Candidates, long TotalWeight)
{
    public int Select(long roll)
    {
        if (roll < 0 || roll >= TotalWeight)
            throw new ArgumentOutOfRangeException(nameof(roll));
        foreach (var candidate in Candidates)
        {
            if (roll < candidate.Weight) return candidate.ItemId;
            roll -= candidate.Weight;
        }
        throw new InvalidOperationException("道具转换权重与奖池不一致");
    }
}

internal sealed class ItemChangeDefinition(FrozenDictionary<int, ItemChangePool> inputs)
{
    public const string Label = "[item change]";
    public const uint Action = 161;

    public ItemChangePool? Resolve(int itemId) => inputs.GetValueOrDefault(itemId);

    public static ItemChangeDefinition Parse(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve)
    {
        var document = new PvfTokenDocument(tokens, resolve);
        var inputGroups = new Dictionary<int, int>();
        var outputs = new Dictionary<int, ImmutableArray<ItemChangeCandidate>.Builder>();
        foreach (var section in document.Sections)
        {
            if (section.Name is not ("transformation input" or "transformation output")) continue;
            var values = section.Values;
            // ARAD 0415024C / 041502F8 各读一个组号；同名根块重复出现并非重复字段。
            if (!section.IsBlock || !section.Children.IsEmpty || values.Length < 2 ||
                values[0].Value < 0 || values.Any(token => token.Type is not (0 or 1)))
                throw InvalidGroup();

            int group = values[0].Value;
            if (section.Name == "transformation input")
            {
                for (int i = 1; i < values.Length; i++)
                {
                    int item = values[i].Value;
                    if (item <= 0 || !inputGroups.TryAdd(item, group) && inputGroups[item] != group)
                        throw InvalidGroup();
                }
            }
            else
            {
                if ((values.Length - 1) % 2 != 0) throw InvalidGroup();
                if (!outputs.TryGetValue(group, out var rows))
                    outputs.Add(group, rows = ImmutableArray.CreateBuilder<ItemChangeCandidate>());
                for (int i = 1; i < values.Length; i += 2)
                {
                    int item = values[i].Value, weight = values[i + 1].Value;
                    if (item <= 0 || weight < 0) throw InvalidGroup();
                    if (weight > 0) rows.Add(new(item, weight));
                }
            }
        }
        var groups = inputGroups.Values.ToHashSet();
        if (groups.Count == 0 || !groups.SetEquals(outputs.Keys) || outputs.Values.Any(rows => rows.Count == 0) ||
            document.Diagnostics.Any(message => message.EndsWith("transformation input", StringComparison.Ordinal) ||
                message.EndsWith("transformation output", StringComparison.Ordinal)))
            throw InvalidGroup();
        var pools = outputs.ToDictionary(row => row.Key,
            row => new ItemChangePool(row.Value.ToImmutable(), row.Value.Sum(candidate => (long)candidate.Weight)));
        return new(inputGroups.ToFrozenDictionary(row => row.Key, row => pools[row.Value]));

        static InvalidDataException InvalidGroup() => new("无效的道具转换输入或输出组");
    }
}
