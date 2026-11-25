using System.Collections.Immutable;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Quests;
using DfoServer.Infrastructure;
using PvfLib;

namespace DfoServer.Development;

// 管理业务所需资源引用。展示目录、分类筛选及图片处理全部由独立 GM 持有。
internal sealed partial class DevelopmentCatalog(PvfArchive pvf, ItemResources resources, QuestCatalog? quests)
{
    static readonly string[] JobNames = ["swordman", "fighter", "gunner", "mage", "priest", "at gunner", "thief", "at fighter",
        "at mage", "demonic swordman", "creator mage", "at swordman", "knight", "demonic lancer", "at priest", "gun blader"];

    public NpcFavorCatalog? NpcFavor { get; init; }
    public ItemResources Resources => resources;
    // 服务端属性计算器（只读）；未装配时 stats 命令明确拒绝。
    public DfoServer.Game.Characters.CharacterStatComputer? Stats { get; init; }
    // 等级经验表（exp-table / 按经验换算等级）；未装配时 exp-table 明确拒绝。
    public DfoServer.GameWorld.Characters.CharacterGrowthCatalog? Growth { get; init; }
    readonly Lazy<DfoServer.GameWorld.Characters.FatigueBatteryCatalog> battery = new(() =>
        DfoServer.GameWorld.Characters.FatigueBatteryCatalog.Load(pvf), LazyThreadSafetyMode.ExecutionAndPublication);
    public DfoServer.GameWorld.Characters.FatigueBatteryCatalog FatigueBattery => Growth?.FatigueBattery ?? battery.Value;

    public DfoServer.GameWorld.Characters.SkillLearningCatalog? Learning { get; init; }

    // 仅解析当前已学技能；复用游戏职业技能目录，不再建立全职业名称索引。
    public string SkillName(byte job, ushort id)
    {
        string? path = null;
        try
        {
            if (Learning is not null) path = Learning.Get(job, id).Path;
            else if (job < DfoServer.GameWorld.Characters.SkillLearningCatalog.Lists.Length)
            {
                var tokens = pvf.ReadTokens("skill/" + DfoServer.GameWorld.Characters.SkillLearningCatalog.Lists[job]);
                for (int i = 0; i + 1 < tokens.Length; i += 2)
                    if (tokens[i].Type == 0 && tokens[i].Value == id && tokens[i + 1].Type == 6)
                        path = PvfArchive.NormalizePath("skill/" + pvf.ResolveString(tokens[i + 1].Value));
            }
            if (path is not null && !path.Contains("..", StringComparison.Ordinal))
            {
                string name = PvfScript.Section(pvf.ReadText(path), "name").Trim().Trim('`');
                if (name.Length > 0) return name;
            }
        }
        catch (Exception error) when (error is InvalidDataException or FileNotFoundException or KeyNotFoundException) { }
        return "技能 " + id;
    }
    readonly Lazy<(DfoServer.GameWorld.Quests.TitleCatalog Catalog, DfoServer.Game.Titles.TitleAchievementService Service)> titleParts = new(() =>
    {
        var catalog = new DfoServer.GameWorld.Quests.TitleCatalog(pvf, quests ?? throw new InvalidOperationException("任务资源未装配"));
        return (catalog, new(catalog, quests, resources.Items, resources.GoldLimits, resources.EpicPieces));
    }, LazyThreadSafetyMode.ExecutionAndPublication);
    // 称号簿/成就目录与规划服务：按需从已加载 PVF 读取一次，与游戏服务器使用同一实现。
    public DfoServer.GameWorld.Quests.TitleCatalog Titles => titleParts.Value.Catalog;
    public DfoServer.Game.Titles.TitleAchievementService TitleService => titleParts.Value.Service;
    public QuestCatalog Quests => quests ?? throw new InvalidOperationException("任务资源未装配");
    public static string JobTag(byte job) => job < JobNames.Length ? "[" + JobNames[job] + "]" : "";

    readonly Lazy<ImmutableDictionary<byte, DfoServer.GameWorld.Characters.CharacterGrowthOptions>> growthOptions = new(() =>
    {
        var map = ImmutableDictionary.CreateBuilder<byte, DfoServer.GameWorld.Characters.CharacterGrowthOptions>();
        foreach (var entry in DfoServer.GameWorld.Characters.CharacterCatalog.ReadJobList(pvf))
        {
            string text = pvf.ReadText("character/" + entry.Value);
            map[(byte)entry.Key] = DfoServer.GameWorld.Characters.CharacterCatalog.ParseGrowthOptions(text, (byte)entry.Key);
        }
        return map.ToImmutable();
    }, LazyThreadSafetyMode.ExecutionAndPublication);
    public DfoServer.GameWorld.Characters.CharacterGrowthOptions GrowthOptions(byte job) =>
        growthOptions.Value.TryGetValue(job, out var options) ? options : throw new InvalidDataException("职业成长名册不存在");

    // 名称直接投影游戏已解析的任务声明，不重读全量脚本、不复制名称表或启动后台任务。
    readonly IReadOnlyDictionary<int, string> questNames = new QuestNameView(quests);
    public IReadOnlyDictionary<int, string> QuestNames => questNames;

    public string QuestName(int id) => QuestNames.TryGetValue(id, out var name) ? name : "任务 " + id;

    // 称号簿任务脚本通常没有 [name]，客户端显示的是称号簿槽位上的称号物品名。
    ImmutableDictionary<int, string>? titleItemNames;
    readonly object titleNameGate = new();
    public string DisplayQuestName(int id)
    {
        if (QuestNames.TryGetValue(id, out var name) && name.Length > 0) return name;
        return TitleItemNames.TryGetValue(id, out var itemName) && itemName.Length > 0 ? itemName : "任务 " + id;
    }

    ImmutableDictionary<int, string> TitleItemNames
    {
        get
        {
            if (titleItemNames is not null) return titleItemNames;
            lock (titleNameGate)
            {
                if (titleItemNames is not null) return titleItemNames;
                var byQuest = new Dictionary<int, int>();
                foreach (var slot in Titles.Slots.Values)
                    if (slot.QuestId > 0 && !slot.Items.IsDefaultOrEmpty && !byQuest.ContainsKey(slot.QuestId))
                        byQuest[slot.QuestId] = slot.Items[0];
                var map = ImmutableDictionary.CreateBuilder<int, string>();
                foreach (var quest in Titles.Quests.Values)
                {
                    if (QuestNames.ContainsKey(quest.Quest.Id) || !byQuest.TryGetValue(quest.Quest.Id, out int itemId)) continue;
                    try
                    {
                        string itemName = resources.Items.Get(itemId).Name.Trim();
                        if (itemName.Length > 0) map[quest.Quest.Id] = itemName;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or KeyNotFoundException) { }
                }
                titleItemNames = map.ToImmutable();
                return titleItemNames;
            }
        }
    }

    public static IReadOnlyList<string> JobList => JobNames;
    public static bool JobKnown(string tag) => Array.IndexOf(JobNames, tag) >= 0;

    sealed class QuestNameView(QuestCatalog? source) : IReadOnlyDictionary<int, string>
    {
        static string Name(StoryQuest quest) => quest.Definition?.Values("name")
            .FirstOrDefault(value => value.Text is not null).Text?.Trim().Trim('`') ?? "";
        public bool TryGetValue(int id, out string value)
        {
            value = source is not null && source.TryGet(id, out var quest) ? Name(quest) : "";
            return value.Length > 0;
        }
        public string this[int key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();
        public bool ContainsKey(int key) => TryGetValue(key, out _);
        public IEnumerable<int> Keys => this.Select(entry => entry.Key);
        public IEnumerable<string> Values => this.Select(entry => entry.Value);
        public int Count => this.Count(_ => true);
        public IEnumerator<KeyValuePair<int, string>> GetEnumerator()
        {
            foreach (var quest in source?.All ?? [])
                if (Name(quest) is { Length: > 0 } name) yield return new(quest.Id, name);
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
