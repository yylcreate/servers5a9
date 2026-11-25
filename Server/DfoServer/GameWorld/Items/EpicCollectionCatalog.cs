using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DfoServer.GameWorld.Items;

internal readonly record struct EpicCollectionEntry(int ItemId, byte Level);

internal sealed class EpicCollectionCatalog
{
    internal const byte NativeBoxIndex = 9;
    internal const int FirstNativeReward = 101;
    internal const int BitsPerGrade = 8;
    internal const int FirstDisplayReward = 201;
    internal const int DisplayBoxCount = 3;

    readonly ItemCatalog items;
    readonly FrozenDictionary<(byte Level, string Name), int> byName;
    readonly FrozenDictionary<int, EpicCollectionEntry> byId;

    EpicCollectionCatalog(ItemCatalog items, IEnumerable<ItemTemplate> representatives)
    {
        this.items = items;
        var templates = representatives.OrderBy(item => item.MinimumLevel).ThenBy(item => item.Id).ToArray();
        byName = templates.ToFrozenDictionary(item => (item.MinimumLevel, item.Name), item => item.Id);
        Entries = templates.Select(item => new EpicCollectionEntry(item.Id, item.MinimumLevel)).ToImmutableArray();
        byId = Entries.ToFrozenDictionary(entry => entry.ItemId);
        OpeningRevision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', Entries.Select(entry => FormattableString.Invariant($"{entry.Level} {entry.ItemId}"))))));
    }

    internal ImmutableArray<EpicCollectionEntry> Entries { get; }
    internal string OpeningRevision { get; }

    // 原窗口从最大箱号向下绘制，左列依次显示85、90、95级。
    internal static byte DisplayBoxFor(int level) => (byte)(3 - (level - 85) / 5);
    internal static int DisplayRewardFor(byte box) => FirstDisplayReward + DisplayBoxCount - box;

    internal static bool IsDisplayBox(CollectBoxEntry box) =>
        box.Index is >= 1 and <= DisplayBoxCount &&
        box.Slots.Any(slot => slot.Metadata is >= FirstDisplayReward and < FirstDisplayReward + DisplayBoxCount);

    internal void ValidateDisplayBoxes(CollectBoxCatalog boxes)
    {
        if (boxes.Entries.Length != DisplayBoxCount)
            throw new InvalidDataException("史诗收集箱必须恰好配置三个显示箱");
        foreach (var group in Entries.GroupBy(entry => entry.Level))
        {
            var box = boxes.Get(DisplayBoxFor(group.Key));
            int columns = box.SlotsPerRow;
            if (columns is not (2 or 4) || box.Rows != (group.Count() + columns - 1) / columns ||
                box.ResolveExpiration(null) is not null || !box.Extensions.IsEmpty ||
                !box.Slots.Where(slot => slot.ItemId > 0).Select(slot => slot.ItemId).SequenceEqual(group.Select(entry => entry.ItemId)) ||
                box.Slots.Any(slot => slot.ItemId > 0 && slot.Metadata != DisplayRewardFor(box.Index)))
                throw new InvalidDataException("史诗收集箱界面格位与冻结目录不一致: " + box.Index);
        }
    }

    internal bool TryGet(int itemId, out EpicCollectionEntry entry) => byId.TryGetValue(itemId, out entry);

    internal int Resolve(int itemId)
    {
        if (byId.ContainsKey(itemId))
            return itemId;
        return items.TryGet(itemId, out var item) && Eligible(item)
            ? byName.GetValueOrDefault((item.MinimumLevel, item.Name))
            : 0;
    }

    internal static CollectBoxEntry? FindNativeBox(CollectBoxCatalog boxes)
    {
        if (!boxes.TryGet(NativeBoxIndex, out var box))
            return null;
        if (box.Slots.Length != 3 * BitsPerGrade || box.ResolveExpiration(null) is not null ||
            !box.Slots.Select(slot => slot.Metadata).SequenceEqual(Enumerable.Range(FirstNativeReward, 3 * BitsPerGrade)) ||
            box.Slots.Any(slot => slot.ItemId <= 0))
            throw new InvalidDataException("史诗收集箱的原生属性配置与收录目录不匹配");
        return box;
    }

    internal static EpicCollectionCatalog Load(ItemCatalog items)
    {
        using var source = typeof(EpicCollectionCatalog).Assembly.GetManifestResourceStream("DfoServer.Resources.epic-collection.txt")
            ?? throw new InvalidDataException("缺少史诗收集箱目录");
        using var reader = new StreamReader(source);
        var representatives = new List<ItemTemplate>(577);
        while (reader.ReadLine() is { } line)
        {
            var columns = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length != 2 || !byte.TryParse(columns[0], NumberStyles.None, CultureInfo.InvariantCulture, out byte level) ||
                !int.TryParse(columns[1], NumberStyles.None, CultureInfo.InvariantCulture, out int id))
                throw new InvalidDataException("史诗收集箱目录行格式无效");
            var item = items.Get(id);
            if (item.MinimumLevel != level || !Eligible(item))
                throw new InvalidDataException("史诗收集箱目录模板无效: " + id);
            representatives.Add(item);
        }
        if (representatives.Count(item => item.MinimumLevel == 85) != 185 ||
            representatives.Count(item => item.MinimumLevel == 90) != 147 ||
            representatives.Count(item => item.MinimumLevel == 95) != 245)
            throw new InvalidDataException("史诗收集箱目录件数不符");
        return new(items, representatives);
    }

    static bool Eligible(ItemTemplate item) => item.Kind == ItemKind.Equipment && item.Rarity == 4 &&
        item.MinimumLevel is 85 or 90 or 95 && (item.EquipmentSlot == 12 || item.EquipmentSlot is >= 14 and <= 25) &&
        !string.IsNullOrWhiteSpace(item.Name);
}
