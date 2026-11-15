using System.Collections.Immutable;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Raids;
using DfoServer.Network.Builders;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class AntonRaidBattleTests
{
    // 只用于隔离状态机/协议的合成阶段；真实安徒恩资源仍从共享PVF独立验证。
    internal static RaidScript Script(params int[] dungeons) => new("fixture/raid.etc", new(19, 2), null, null,
        ImmutableDictionary<string, int>.Empty.Add("[hp]", 7),
        dungeons.Select((id, phase) => new RaidPhase("fixture" + phase,
            [new(id, RaidDungeonState.Open, "[hp]", 1, 1)],
            [new([new("[on change dungeon state]", 0, id, null, null, null, []),
                    new("[check dungeon state]", 1, id, null, RaidDungeonState.Clear, null, [])],
                [new("[clear phase]", 2, null, null, null, null, [])])], [])).ToImmutableArray(), [], []);

    public static void RunCore()
    {
        int before = Count;
        Bytes(RaidCombatPackets.Dungeons(0, [(210, RaidDungeonState.Open), (218, RaidDungeonState.Hide)], 221),
            [0, 2, 210, 0, 0, 0, 0, 218, 0, 0, 0, 2, 221, 0, 0, 0], "585独立字节预期覆盖6+5N、状态与感染索引");
        Bytes(RaidCombatPackets.DungeonState(210, 0, RaidDungeonState.Clear), [210, 0, 0, 0, 0, 3], "586末字节才是新状态");
        Reject<InvalidDataException>(() => RaidCombatPackets.Dungeons(0, [(210, RaidDungeonState.Open), (210, RaidDungeonState.Hide)], 0),
            "585拒绝重复键，避免客户端顺序覆盖");
        var battle = new AntonRaidBattle(Script(10, 20));
        var identity = new DungeonRunIdentity(1, 0, 1, Guid.NewGuid(), 1);
        var map = new DungeonMap("boss", new(0, 0), 77, "fixture/boss.map");
        var fact = new DungeonClearFact(identity, 10, [Guid.NewGuid()]) { ClearMap = map };
        That(battle.BindDungeon(identity, 10), "阶段接收已安装的正式副本身份");
        int completed = 0;
        Parallel.For(0, 8, _ => { if (battle.CompleteDungeon(fact) is not null) Interlocked.Increment(ref completed); });
        That(completed == 1 && battle.View is { State: AntonRaidBattleState.Reward, Phase: 0, Revision: 1 },
            "同一已提交清图并发只推进一次到阶段奖励");
        Bytes(RaidCombatPackets.State(battle.View), [3, 0], "587按已证u8/i8发出奖励阶段");
        var first = battle.View;
        That(battle.AdvanceAfterRewards(first.Instance, first.Revision)?.After is { Phase: 1, State: AntonRaidBattleState.Fighting },
            "阶段奖励完成后初始化下一阶段");
        var next = identity with { InstanceId = Guid.NewGuid(), TaskAttempt = 2 };
        That(battle.BindDungeon(next, 20), "下一阶段绑定新的正式副本实例");
        That(battle.CompleteDungeon(fact) is null && battle.CompleteDungeon(fact with { Identity = next, DungeonId = 20 }) is not null,
            "上一阶段迟到清图不推进，新阶段真实身份推进");
        var final = battle.View;
        That(battle.AdvanceAfterRewards(final.Instance, final.Revision)?.After.State == AntonRaidBattleState.Completed,
            "末阶段奖励完成后进入已完成状态");
        Bytes(RaidCombatPackets.Result(new(2, 1, 0x12345678, 0x9abc, 4, 7)),
            [2, 1, 0x78, 0x56, 0x34, 0x12, 0xbc, 0x9a, 4, 7], "601独立编码验证读宽与字段顺序");
        Bytes(RaidCombatPackets.Reward(1, [new(0x1234, 5, [new(7, 0x89abcdef, 0x2345, 9)])]),
            [1, 1, 0x34, 0x12, 5, 1, 7, 0xef, 0xcd, 0xab, 0x89, 0x45, 0x23, 9], "600安徒恩专用布局没有普通分支额外u32");
        // 01DC8E9F/8EB5分别回跳内外循环；不以单行单项用例代替嵌套读序证据。
        Bytes(RaidCombatPackets.Reward(0, [new(0xabcd, 4, [new(1, 0x12345678, 0x9abc, 2), new(3, 0x89abcdef, 0xfedc, 4)]),
                new(0x5678, 6, []), new(0xffff, 7, [new(5, 0x10203040, 0x5060, 6)])]),
            [0, 3, 0xcd, 0xab, 4, 2, 1, 0x78, 0x56, 0x34, 0x12, 0xbc, 0x9a, 2,
                3, 0xef, 0xcd, 0xab, 0x89, 0xdc, 0xfe, 4, 0x78, 0x56, 6, 0,
                0xff, 0xff, 7, 1, 5, 0x40, 0x30, 0x20, 0x10, 0x60, 0x50, 6],
            "600多行、多项与中间空行均保留直接8B项，不附加Luke尾列；数值为显式合成输入");
        var slots = new AntonRewardCards();
        That(slots.Select(0, 1, 1, 3) == 3, "界面第四张为wire3");
        That(slots.Select(0, 2, 1, 3) == 0 && slots.Select(0, 3, 1, 3) == 1 && slots.Select(0, 4, 1, 3) == 2,
            "同队冲突依次分配空位，无重复占位");
        That(slots.Select(0, 1, 1, 0) == 3, "重复点击或另一牌种保留原选择");
        That(slots.MatchesReplay(0, 2, 3, 0) && !slots.MatchesReplay(0, 2, 1, 0) &&
            !slots.MatchesReplay(1, 2, 3, 0), "仅原始点击可映射回冲突分配，未知牌位和旧阶段不得扩大回放");
        That(slots.Select(0, 5, 1, 3) is null, "同队四位满时拒绝，不覆盖别人");
        That(slots.Select(0, 5, 2, 3) == 3 && slots.Select(1, 1, 1, 0) == 0, "分队和阶段独立");
        That(slots.Select(0, 6, 2, 4) is null && slots.Select(0, 6, 0, 0) is null && slots.Select(2, 6, 2, 0) is null,
            "非法牌位、分队和阶段拒绝");
        var additionScript = Script(10);
        additionScript = additionScript with { Symbols = additionScript.Symbols.Add("[signal]", 8).Add("[counter]", 9),
            Phases = additionScript.Phases.SetItem(0, additionScript.Phases[0] with { Rules = [new(
                [new("[on change symbol]", 0, null, "[signal]", null, null, [])],
                [new("[set]", 1, null, "[counter]", null, null, [1]) { Operator = "[+]" }])] }) };
        var arithmetic = new AntonRaidBattle(additionScript);
        arithmetic.SetMechanism(arithmetic.Instance, arithmetic.View.Revision, "[signal]", 1);
        arithmetic.SetMechanism(arithmetic.Instance, arithmetic.View.Revision, "[signal]", 2);
        That(arithmetic.View.Symbols["[counter]"] == 2, "Anton共享算术同样累计加法，不能仍把[+]误当赋值");
        arithmetic.SetMechanism(arithmetic.Instance, arithmetic.View.Revision, "[counter]", int.MaxValue);
        var unchanged = arithmetic.View;
        Reject<OverflowException>(() => arithmetic.SetMechanism(arithmetic.Instance, arithmetic.View.Revision, "[signal]", 3),
            "Anton共享加法也有溢出保护");
        That(ReferenceEquals(unchanged, arithmetic.View), "算术失败不发布部分输入符号");
        Migration(104);
        Migration(107);
        Console.WriteLine($"PASS {Count - before} 攻坚阶段成功、并发清图与结果展示断言");
    }

    static void Migration(int previousVersion)
    {
        string directory = Path.Combine(Path.GetTempPath(), "s5a9-raid-schema-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "game.db");
        try
        {
            _ = new SqliteGameDatabase(path);
            using (var db = Open())
            {
                using var command = db.CreateCommand();
                DatabaseSchemaTests.RewindRaidLifecycle(db);
                DatabaseSchemaTests.RemoveEmptyAuctionGoldFixtureSchema(command.Connection!);
                command.CommandText = $"DROP TABLE character_raid_reward_receipts; PRAGMA user_version={previousVersion}";
                command.ExecuteNonQuery();
            }
            _ = new SqliteGameDatabase(path);
            using (var db = Open())
            {
                using var command = db.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name IN('character_raid_reward_receipts','character_raid_rewards_week')";
                That(Convert.ToInt64(command.ExecuteScalar()) == 2, $"v{previousVersion}升级原子建立攻坚回执与周索引");
                command.CommandText = "PRAGMA user_version";
                That(Convert.ToInt64(command.ExecuteScalar()) == SqliteMigrations.CurrentVersion, "攻坚迁移完成后发布当前schema版本");
            }
        }
        finally { if (Directory.Exists(directory)) TestFiles.DeleteDirectory(directory, true); }

        SqliteConnection Open()
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); db.Open(); return db;
        }
    }

    internal static void RunResources( RaidScript script)
    {
        var battle = new AntonRaidBattle(script);
        That(battle.DungeonSnapshot(battle.View).Length == 14 && battle.DungeonSnapshot(battle.View)
            .All(row => row.State == (row.Id == 210 ? RaidDungeonState.Open : RaidDungeonState.Hide)),
            "真实初始14图仅210开放，下一阶段7图隐藏，不套下一阶段初始open");
        Clear(210);
        That(battle.View.Dungeons[213] == RaidDungeonState.Open && battle.View.Dungeons[215] == RaidDungeonState.Open &&
            battle.View.Deferred.Values.Any(c => c.Tag == "[reserve dungeon state]"),
            "真实脚本烟雾clear开放双腿，延迟开图保留待调度声明");
        Clear(213);
        That(battle.View.State == AntonRaidBattleState.Fighting, "真实双腿规则等待第二条腿");
        Clear(215);
        That(battle.View.State == AntonRaidBattleState.Reward && battle.View.Symbols["[1phase success]"] == 1,
            "真实51条规则中的双腿clear经成功符号完成第一阶段");
        var first = battle.View; battle.AdvanceAfterRewards(first.Instance, first.Revision);
        That(battle.View is { Phase: 1, State: AntonRaidBattleState.Fighting } && battle.View.Symbols["[black volcano barrier]"] == 10000,
            "真实第二阶段初始化规则安装屏障原始值");
        That(battle.View.Dungeons.All(row => row.Value == (row.Key is 218 or 219 ? RaidDungeonState.Open : RaidDungeonState.Hide)),
            "领域夹具跳过无策略的正式奖励门禁后，阶段1只有218/219开放");
        Clear(218);
        That(battle.View.Dungeons[218] == RaidDungeonState.Open && battle.View.Symbols["[218 dgn hp]"] == 0 &&
            battle.View.State == AntonRaidBattleState.Fighting,
            "阶段1能源218清图重开自身并清资源HP，不提前完成阶段");
        foreach (int hatchery in new[] { 221, 222, 223, 224 })
            That(!battle.BindDungeon(new(1, 0, 1, Guid.NewGuid(), 1), (uint)hatchery),
                hatchery + " 未由未知计时/随机孵化动作打开时，领域层不能绑定清图");
        Clear(219);
        That(battle.View.Dungeons.All(row => row.Value == (row.Key == 220 ? RaidDungeonState.Open : RaidDungeonState.Hide)),
            "真实火山219 clear仅开放心脏220，其余阶段图全部隐藏");
        Clear(220);
        That(battle.View.State == AntonRaidBattleState.Reward, "真实心脏clear规则完成第二阶段");
        var final = battle.View;
        That(battle.AdvanceAfterRewards(final.Instance, final.Revision)?.After.State == AntonRaidBattleState.Completed,
            "无人奖励策略的纯领域夹具完成第二阶段；不表示正式成员能越过奖励门禁");
        PhaseZeroResource(script);

        void Clear(int id)
        {
            var identity = new DungeonRunIdentity(1, 0, 1, Guid.NewGuid(), 1);
            That(battle.BindDungeon(identity, checked((uint)id)), "资源执行夹具绑定当前开放副本");
            var fact = new DungeonClearFact(identity, checked((uint)id), [Guid.NewGuid()])
                { ClearMap = new("boss", new(0, 0), 77, "fixture/resource-clear.map") };
            That(battle.CompleteDungeon(fact) is not null, "资源规则消费已验证清图输入，非自然客户端清图证明");
        }
    }

    // 真实 anton.etc 的阶段 0 clear 声明。不调用延迟开图，也不把计时原值当成秒。
    static void PhaseZeroResource(RaidScript script)
    {
        var battle = new AntonRaidBattle(script);
        void Clear(int id)
        {
            var identity = new DungeonRunIdentity(1, 0, 1, Guid.NewGuid(), 1);
            That(battle.BindDungeon(identity, checked((uint)id)), "资源夹具绑定当前开放的阶段 0 图");
            var fact = new DungeonClearFact(identity, checked((uint)id), [Guid.NewGuid()])
                { ClearMap = new("boss", new(0, 0), 77, "fixture/resource-clear.map") };
            That(battle.CompleteDungeon(fact) is not null, "真实规则消费已验证清图");
        }
        Clear(210);
        string timers = string.Join(",", battle.View.Timers.OrderBy(row => row.Key.DungeonId).ThenBy(row => row.Key.Kind)
            .Select(row => $"{row.Key.Kind}/{row.Key.DungeonId}={row.Value}"));
        That(battle.View.Dungeons[210] == RaidDungeonState.Hide && battle.View.Dungeons[211] == RaidDungeonState.Close &&
            new[] { 212, 213, 214, 215 }.All(id => battle.View.Dungeons[id] == RaidDungeonState.Open) &&
            battle.View.Dungeons[216] == RaidDungeonState.Hide && battle.View.Symbols["[1phase success]"] == 0 &&
            battle.View.Timers[new RaidTimer(2, 211)] == 300 && battle.View.Timers[new RaidTimer(1, 212)] == 300 &&
            battle.View.Timers[new RaidTimer(1, 214)] == 300 &&
            battle.View.Deferred.Values.Any(clause => clause.Tag == "[reserve dungeon state]" && clause.DungeonId == 216 &&
                clause.State == RaidDungeonState.Open && clause.RawIntegers[^1] == 20),
            "真实 210 clear 的战况与计时原值 " + timers);
        That(battle.ExpireTimer(battle.Instance, battle.View.Revision, new RaidTimer(1, 212)) is null, "真实安徒恩计时原值不能到期");
        Clear(212);
        That(battle.View.Dungeons[212] == RaidDungeonState.Close && !battle.View.Timers.ContainsKey(new RaidTimer(1, 212)) &&
            battle.View.Timers[new RaidTimer(2, 212)] == 150 &&
            battle.View.Deferred.Values.Any(clause => clause.Tag == "[reserve dungeon state]" && clause.DungeonId == 212 &&
                clause.RawIntegers[^1] == 150),
            "真实 212 clear 关闭并保留 150");
        Clear(214);
        That(battle.View.Dungeons[214] == RaidDungeonState.Close && battle.View.Timers[new RaidTimer(2, 214)] == 150 &&
            battle.View.Deferred.Values.Any(clause => clause.Tag == "[reserve dungeon state]" && clause.DungeonId == 214 &&
                clause.RawIntegers[^1] == 150),
            "真实 214 clear 关闭并保留 150");
        Clear(213);
        That(battle.View.State == AntonRaidBattleState.Fighting && battle.View.Symbols["[1phase success]"] == 0 &&
            battle.View.Dungeons[213] == RaidDungeonState.Clear, "真实单腿 clear 不结束阶段");
        Clear(215);
        That(battle.View.State == AntonRaidBattleState.Reward && battle.View.Phase == 0 &&
            battle.View.Symbols["[1phase success]"] == 1 && battle.View.Timers.IsEmpty &&
            new[] { 210, 211, 212, 213, 214, 215, 216 }.All(id => battle.View.Dungeons[id] == RaidDungeonState.Hide),
            "真实双腿 clear 记录阶段成功并进入 Reward，阶段号仍是 0");
    }
}
