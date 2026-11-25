using static DfoServer.Testing.TestCheck;
using DfoServer.GameWorld.Items;
using PvfLib;

namespace DfoServer;

internal static class StackableCatalogTests
{
    private static readonly string[] Strings =
    [
        "[stackable type]", "[stack limit]", "[price]", "[sell price]", "[minimum level]", "[item group name]",
        "[material]", "material group", "a.stk", "../outside.stk", "/a.stk", "C:" + "\\a.stk", "a.equ", "dir\\A.stk"
    ];

    public static void Run(PvfArchive pvf)
    {
        int checks = Count;
        var catalog = StackableCatalog.Load(pvf);
        var expected = ItemCatalogTests.ReadOriginalIndexDeclarations(pvf, "stackable", 0);
        That(expected.ContainsKey(0), "实际堆叠列表保留金币ID0，不限定修改版PVF的模板总数");
        That(catalog.TemplateCount == expected.Count && catalog.TemplateIds.Count == expected.Count &&
            catalog.TemplateIds.Distinct().Count() == expected.Count &&
            catalog.TemplateIds.SequenceEqual(expected.Keys.Order()),
            "完整堆叠目录ID集合与独立原始列表逐项一致，无缺失或额外模板");
        StackableFile gold = catalog.Get(0);
        That(gold.ScriptPath == "stackable/gold.stk" && gold.TypeDeclaration!.Label == "[waste]" &&
            gold.TypeDeclaration.Parameters.SequenceEqual(new[] { 0 }) && gold.DeclaredMinimumLevel == 1 &&
            gold.DeclaredStackLimit is null && gold.DeclaredPrice is null, "金币资源缺容量价格而不赠造实例");
        StackableFile potion = catalog.Get(1051);
        That(potion.ScriptPath == "stackable/ptn_stone.stk" && potion.TypeDeclaration!.Label == "[waste]" &&
            potion.TypeDeclaration.Parameters.SequenceEqual(new[] { 6 }) && potion.DeclaredStackLimit == 1000 &&
            potion.DeclaredPrice == 300 && potion.DeclaredMinimumLevel == 1 && potion.DeclaredItemGroupName == "potion" &&
            potion.DeclaredSellPrice is null, "石化恢复剂实际原始声明");
        StackableFile cube = catalog.Get(3037);
        // 售价随PVF版本调整，独立重读原文唯一[price]标签取期望，不写死某一版数值；材料缺[stack limit]仍不猜容量。
        That(cube.ScriptPath == "stackable/material/cubepiece_clear.stk" && cube.TypeDeclaration!.Label == "[material]" &&
            cube.TypeDeclaration.Parameters.SequenceEqual(new[] { 2 }) && cube.DeclaredPrice == SingleIntTag(pvf, cube.ScriptPath, "[price]") &&
            cube.DeclaredStackLimit is null && cube.DeclaredItemGroupName == "cube stuff", "材料缺limit不猜容量");
        StackableFile recipe = catalog.Get(2631000);
        That(recipe.ScriptPath == "stackable/recipe/nrcp_lswd_2choro14.equ" && recipe.TypeDeclaration!.Label == "[recipe]" &&
            recipe.TypeDeclaration.Parameters.SequenceEqual(new[] { 1 }) && recipe.DeclaredPrice == 1000 &&
            recipe.DeclaredMinimumLevel is null, "真实列表中的equ扩展配方按token脚本读取，不猜装备分类");
        That(catalog.Get(10002064).TypeDeclaration!.Parameters.SequenceEqual(new[] { 3, 0 }), "实际优惠券保留额外参数而不猜枚举");
        StackableFile repeatedType = catalog.Get(2660474);
        That(repeatedType.TypeDeclaration is { Label: "[cera package]", Parameters: [0] } &&
            !repeatedType.UnsupportedFields.Contains("stackable type"),
            "真实完整重复堆叠类型按末声明读取，不误报unsupported");
        StackableFile repeatedPrice = catalog.Get(10002199);
        That(repeatedPrice.DeclaredPrice is null && repeatedPrice.UnsupportedFields.Contains("price"),
            "真实重复价格仍保留unsupported，不猜覆盖规则");
        That(ReferenceEquals(catalog.Get(1051), potion), "lazy查询复用不可变定义");
        // 验证全索引均可读取，特殊字段可以未知，但不能漏掉模板或默默用另一个文件。
        IEnumerable<StackableFile> Definitions()
        {
            foreach (int id in expected.Keys)
            {
                var definition = catalog.Get(id);
                if (definition.TemplateId != id || definition.ScriptPath != expected[id] ||
                    pvf.FindFile(definition.ScriptPath)?.DataType != 1)
                    throw new InvalidOperationException("FAIL 堆叠索引模板路径或脚本类型不一致: " + id);
                yield return definition;
            }
        }
        StackableActionTests.Survey(Definitions());
        That(true, $"原始列表全部{expected.Count}项真实堆叠脚本可读且ID路径保持对应");
        Reject<KeyNotFoundException>(() => catalog.Get(-1));
        Reject<KeyNotFoundException>(() => catalog.Get(int.MaxValue));

        PvfToken[] valid =
        [
            new(3, 0), new(6, 6), new(0, 2), new(3, 1), new(0, 1000), new(3, 2), new(0, 100),
            new(3, 3), new(0, 10), new(3, 4), new(0, 1), new(3, 5), new(6, 7)
        ];
        var fixture = Parse(valid);
        string[] missingActionFields = ["action type", "maximum level", "use action packet", "usable job",
            "levelup range", "cool time"];
        string[] missingFields = [.. missingActionFields, "stack in account inventory"];
        That(fixture.TypeDeclaration!.Label == "[material]" && fixture.DeclaredStackLimit == 1000 && fixture.DeclaredPrice == 100 &&
            fixture.DeclaredSellPrice == 10 && fixture.DeclaredMinimumLevel == 1 && fixture.DeclaredItemGroupName == "material group" &&
            !fixture.HasStackInAccountInventory && fixture.DeclaredStackInAccountInventory is null &&
            fixture.UnsupportedFields.ToHashSet(StringComparer.Ordinal).SetEquals(missingFields),
            "固定token基础声明完整读取，可选地点缺省不限制，缺失的其他字段仍保留未知");
        var absent = Parse([]);
        That(absent.DeclaredStackLimit is null && !absent.HasStackInAccountInventory &&
            absent.DeclaredStackInAccountInventory is null && absent.UnsupportedFields.ToHashSet(StringComparer.Ordinal).SetEquals(
            ["stackable type", "stack limit", "price", "sell price", "minimum level", "item group name", .. missingFields]),
            "缺失的基础、使用及账号材料字段明确保留未知，可选地点缺省不限制");
        That(Parse([new(3, 0), new(6, 6), new(0, 1), new(0, 2), new(0, 3), new(0, 4)])
            .TypeDeclaration!.Parameters.SequenceEqual(new[] { 1, 2, 3, 4 }), "保留四个原始类型参数");
        That(Parse([new(3, 0), new(6, 6), new(0, 1), new(0, 2), new(0, 3)]).TypeDeclaration is null,
            "未确认的三参数形状unknown");
        That(Parse([new(3, 0), new(0, 2), new(0, 1)]).TypeDeclaration is null, "类型标签token不符不猜分类");
        That(Parse([new(3, 1), new(0, 5), new(0, 6)]).DeclaredStackLimit is null, "多项limit声明不猜首项");
        That(Parse([.. valid, new(3, 1), new(0, 99)]).DeclaredStackLimit is null, "重复标量不猜覆盖");
        That(Parse([new(3, 1), new(0, 0)]).DeclaredStackLimit == 0, "原始零声明保留而不替换为容量默认");
        Reject<InvalidDataException>(() => Parse([new(3, 1), new(0, -1)]));
        Reject<InvalidDataException>(() => Parse([new(3, 2), new(2, 100)]));
        PvfToken[] index = [new(0, 0), new(6, 8), new(0, 1), new(6, 13)];
        var paths = Index(index);
        That(paths[0] == "stackable/a.stk" && paths[1] == "stackable/dir/a.stk", "列表ID0及大小写反斜杠归一");
        Reject<InvalidDataException>(() => Index([]));
        Reject<InvalidDataException>(() => Index(index[..^1]));
        Reject<InvalidDataException>(() => Index([new(0, -1), new(6, 8)]));
        Reject<InvalidDataException>(() => Index([new(6, 0), new(6, 8)]));
        Reject<InvalidDataException>(() => Index([new(0, 1), new(0, 8)]));
        Reject<InvalidDataException>(() => Index([new(0, 1), new(6, 8), new(0, 1), new(6, 13)]));
        foreach (int badPath in new[] { 9, 10, 11 })
            Reject<InvalidDataException>(() => Index([new(0, 1), new(6, badPath)]));
        That(Index([new(0, 1), new(6, 12)])[1] == "stackable/a.equ", "索引中的非stk扩展允许作为真实token资源");
        Reject<InvalidDataException>(() => PvfItemIndex.Stackable([new(0, 1), new(6, 12)], id => Strings[id],
            path => path != "stackable/a.equ"));
        Reject<InvalidDataException>(() => PvfItemIndex.Stackable(index, id => Strings[id], _ => false));
        Console.WriteLine($"PASS {Count - checks} 堆叠物品全索引、真实声明和非法token断言");

    }

    private static int? SingleIntTag(PvfArchive pvf, string path, string tag)
    {
        PvfToken[] tokens = pvf.ReadTokens(path);
        int? value = null;
        int count = 0;
        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Type == 3 && tokens[i + 1].Type == 0 && pvf.ResolveString(tokens[i].Value) == tag)
            {
                value = tokens[i + 1].Value;
                count++;
            }
        }
        return count == 1 ? value : null;
    }

    private static StackableFile Parse(PvfToken[] tokens) => StackableFile.Parse(1, "stackable/fixture.stk", tokens, id => Strings[id]);
    private static Dictionary<int, string> Index(PvfToken[] tokens) => PvfItemIndex.Stackable(tokens, id => Strings[id], _ => true);
}
