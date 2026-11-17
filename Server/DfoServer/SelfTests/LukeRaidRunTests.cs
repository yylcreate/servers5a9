using System.Collections.Immutable;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Raids;
using DfoServer.Network.Builders;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class LukeRaidRunTests
{
    // 复用启动测试的八名真实owner；这里隔离Battle预留/状态边界，不代替Runtime入场验收。
    internal static void RunCore(RaidActor[] actors)
    {
        int before = Count;
        Bytes(RaidCombatPackets.Symbols([(67, 3), (140, -1)]),
            [2, 67, 0, 0, 0, 3, 0, 0, 0, 140, 0, 0, 0, 255, 255, 255, 255], "583显式symbol ID及完整有符号位型");
        Bytes(RaidCombatPackets.DungeonState(5055, 0, RaidDungeonState.Open), [191, 19, 0, 0, 0, 0], "586完整6B保留中间字节");
        Reject<InvalidDataException>(() => RaidCombatPackets.Symbols([(0, 0)]), "快照不能注入共享清表哨兵");
        var script = AntonRaidBattleTests.Script(10, 20);
        var executionScript = script with { Symbols = script.Symbols.Add("[kill all character]", 102) };
        var lukeDisplay = new AntonRaidBattle(executionScript, kind: RaidKind.Luke);
        That(lukeDisplay.SymbolSnapshot(lukeDisplay.View).Select(row => row.Id).SequenceEqual(new[] { 7 }) &&
            lukeDisplay.View.Symbols["[kill all character]"] == 0,
            "卢克显示过滤102零事件，保留领域原值及全部普通符号");
        var antonDisplay = new AntonRaidBattle(executionScript);
        That(antonDisplay.SymbolSnapshot(antonDisplay.View).All(row => row.Id != 102),
            "安徒恩同类执行符号零值也不投递结果菜单事件");
        var ordinaryDisplay = new AntonRaidBattle(script with { Symbols = script.Symbols.Add("[other state]", 102) });
        That(ordinaryDisplay.SymbolSnapshot(ordinaryDisplay.View).Single(row => row.Id == 102).Value == 0,
            "按原资源名称与编号匹配，不误删其它同号普通状态");
        script = script with { Phases = script.Phases.SetItem(0, script.Phases[0] with
            { Dungeons = script.Phases[0].Dungeons.Add(new(11, RaidDungeonState.Open, "[hp]", 1, 1)) }) };
        var map = new DungeonMap("boss", new(0, 0), 77, "fixture/boss.map");
        foreach (bool secondCommits in new[] { false, true })
        {
            var battle = Battle(script);
            var first = Bindings(0); var second = Bindings(4);
            var identity = new RaidDungeonIdentity(battle.Instance, 0, 1, RaidKind.Luke);
            using var reservation = battle.ReserveDungeon(identity, 10, first)!;
            That(reservation is not null, "原Battle接受有界第一分队预留");
            That(battle.ReserveDungeon(identity with { Squad = 2 }, 10, second) is null, "另一分队不能预留已占同图");
            using var other = battle.ReserveDungeon(identity with { Squad = 2 }, 11, second)!;
            That(other is not null, "另一图允许另一分队独立预留");
            reservation!.Install(); reservation.Dispose();
            var facts = first.Select(row => (row.Actor, Fact: new DungeonClearFact(row.Identity, 10, [Guid.NewGuid()]) { ClearMap = map })).ToArray();
            That(battle.CompleteLukeDungeon(facts[..3]) is null && !battle.HasPendingTransition &&
                first.All(row => !battle.HasDungeonContribution(row.Actor, row.Identity.InstanceId)), "不完整角色事实不记录也不推进");
            var invalid = facts.ToArray(); invalid[3] = (invalid[3].Actor, invalid[3].Fact with { Identity = invalid[3].Fact.Identity with { TaskAttempt = 9 } });
            That(battle.CompleteLukeDungeon(invalid) is null && !battle.HasPendingTransition, "末成员身份错误整批零事实");
            That(battle.CompleteLukeDungeon(facts) is not null && battle.HasPendingTransition &&
                battle.View is { State: AntonRaidBattleState.Fighting, Phase: 0 } && first.All(row => battle.HasDungeonContribution(row.Actor, row.Identity.InstanceId)),
                "已正式提交全队清图保留四份参与；入场预留/旧Run存在时不提交Reward转换");
            That(battle.CompleteLukeDungeon(facts) is null, "同Run重放不重复推进或参与");
            var clears = battle.RosterClears(battle.View)!;
            That(first.All(row => clears.GetValueOrDefault(row.Actor.Character) == 1) &&
                second.All(row => clears.GetValueOrDefault(row.Actor.Character) == 0),
                "卢克通关列只展示已提交成员事实，未清图另一队保持零，重放不重复计数");
            That(battle.ReserveDungeon(identity, 11, first) is null, "pending拒绝新的入场预留");
            if (secondCommits)
            {
                other!.Install();
                var late = second.Select(row => (row.Actor, Fact: new DungeonClearFact(row.Identity, 11, [Guid.NewGuid()]) { ClearMap = map })).ToArray();
                That(battle.CompleteLukeDungeon(late) is not null && battle.HasPendingTransition &&
                    second.All(row => battle.HasDungeonContribution(row.Actor, row.Identity.InstanceId)),
                    "逻辑阶段终结后第二队已提交清图仍接纳精确参与，不重开旧阶段业务");
            }
            long terminalRevision = battle.View.Revision;
            foreach (var row in first) battle.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
            That(battle.HasPendingTransition, "最后预留释放前保留已提交事实和待转换");
            other!.Dispose(); other.Dispose();
            That(secondCommits == battle.HasPendingTransition, "第二队SQL失败释放预留或成功保活跃Run具有不同退场条件");
            if (secondCommits)
            {
                That(battle.View.State == AntonRaidBattleState.Fighting, "新Run成功安装后仍必须原事务退出才能提交候选");
                foreach (var row in second) battle.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
            }
            That(!battle.HasPendingTransition && battle.View is { State: AntonRaidBattleState.Reward, Phase: 0 } &&
                battle.View.Revision > terminalRevision,
                "最后旧Run释放后仅一次Fighting到Reward，不直接跳phase");
            var settledView = battle.View;
            That(battle.ReleaseDungeon(first[0].Actor,first[0].Identity.InstanceId) is null&&ReferenceEquals(settledView,battle.View),
                "重放旧Run退场不再递增revision或重播阶段转换");
            That(battle.AdvanceAfterRewards(battle.Instance, battle.View.Revision) is null, "未装配Luke奖励合同不得绕过阶段领奖或索引空策略");
            That(first.All(row => battle.HasDungeonContribution(row.Actor, row.Identity.InstanceId)), "释放占用不丢已提交的当前成员参与事实");
        }
        var quiet = script with { Phases = script.Phases.Select(phase => phase with { Rules = [] }).ToImmutableArray() };
        var retained = Battle(quiet);
        var original = Bindings(0);
        var admission = new RaidDungeonIdentity(retained.Instance, 0, 1, RaidKind.Luke);
        using (var reserve = retained.ReserveDungeon(admission, 10, original)!) reserve.Install();
        foreach (var row in original) retained.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
        var replacement = Bindings(0);
        using (var reserve = retained.ReserveDungeon(admission, 10, replacement)!) reserve.Install();
        foreach (var row in original) retained.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
        That(retained.ReserveDungeon(admission with { Squad = 2 }, 10, Bindings(4)) is null, "旧Run迟到释放不触新Run占用");
        foreach (var row in replacement) retained.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
        using var freed = retained.ReserveDungeon(admission with { Squad = 2 }, 10, Bindings(4));
        That(freed is not null, "本Run全员真实释放后图可再次预留");
        var departed = Battle(quiet);
        var group = Bindings(0);
        using (var reserve = departed.ReserveDungeon(new(departed.Instance, 0, 1, RaidKind.Luke), 10, group)!) reserve.Install();
        departed.ReleaseDungeon(group[0].Actor, group[0].Identity.InstanceId);
        var survivors = group.Skip(1).Select(row => (row.Actor, Fact: new DungeonClearFact(row.Identity, 10, [Guid.NewGuid()]) { ClearMap = map })).ToArray();
        That(departed.CompleteLukeDungeon(survivors) is not null &&
            !departed.HasDungeonContribution(group[0].Actor, group[0].Identity.InstanceId) &&
            survivors.All(row => departed.HasDungeonContribution(row.Actor, row.Fact.Identity.InstanceId)),
            "已离开Run但未提交清图的成员不因共享Cleared获得参与资格");
        MonitorCommittedDeaths();
        FinalizeStatusHp();
        ObjectiveGenerations();
        LukeFixedCardRouteTests.RunCore(actors);
        LukeMemberRouteTests.RunCore(actors);
        LukeEnergyObjectTests.RunCore(actors);
        LukeSanctumObjectRulesTests.RunCore(actors);
        Console.WriteLine($"PASS {Count - before} 卢克Run预留、阶段屏障和成员事实断言");

        void MonitorCommittedDeaths()
        {
            var monitor = new LukeMonsterMonitorCatalog(ImmutableDictionary<(int, int), ImmutableArray<LukeMonsterMonitor>>.Empty
                .Add((10, -1), [new(100, false), new(200, false), new(300, true)]), []);
            var cards = new LukeCardSetCatalog(null, []) { Monitors = monitor };
            var program = quiet with { Phases = quiet.Phases.SetItem(0, quiet.Phases[0] with {
                Dungeons = [new(10, RaidDungeonState.Open, "[hp]", 3, 1)] }) };
            var battle = new AntonRaidBattle(program, kind: RaidKind.Luke, lukeCards: cards);
            foreach (var actor in actors) That(battle.JoinStart(actor), "监控测试登记当前owner");
            var start = new DungeonMap("map", new(0, 0), 101, "fixture/monitor-start.map");
            var second = new DungeonMap("map", new(1, 0), 102, "fixture/monitor-second.map");
            var boss = new DungeonMap("boss", new(2, 0), 103, "fixture/monitor-boss.map");
            var unused = new DungeonMap("map", new(0, 1), 104, "fixture/monitor-unused.map");
            var maze = new DungeonMaze(0, 3, 2, "fixture-monitor", [start.Position], [boss.Position], [start, second, boss, unused], []);
            var authority = new MonitorAuthority();
            var source = Create(); Install(source);
            Report([73, 41, 90]);
            That(battle.RecordLukeNamedDeath(actors[0], source.Snapshot.Identity, source, 1000) is null,
                "仅调用目标key不能冒充正式死亡账本");
            var pending = source.PrepareConfirmedDeath(authority.Death(source.Snapshot.Identity, 1000, 1)).Pending!;
            That(pending is not null && battle.RecordLukeNamedDeath(actors[0], source.Snapshot.Identity, source, 1000) is null,
                "待提交死亡候选尚不固定监控百分比");
            source.ConfirmCommittedDeath(pending!);
            That(battle.RecordLukeNamedDeath(actors[0], source.Snapshot.Identity, source, 1000) is null && Values().SequenceEqual(new uint[] { 73, 41, 90 }),
                "同一监控目标还有真实已加载实体存活，首个死亡不能将合并血条清零");
            Kill(1001, 2);
            That(Values().SequenceEqual(new uint[] { 0, 41, 90 }),
                "实际生成的同模板实体全部提交死亡才固定该监控项0，未生成分支不阻塞");
            Report([100, 81, 96]);
            That(Values().SequenceEqual(new uint[] { 0, 81, 96 }),
                "客户端重报100不能复活已死监控项，活目标和物件目标可正常回血");
            var previous = battle.View;
            That(battle.ReportStatusHp(actors[0], source.Snapshot.Identity, new(1, [actors[0].Character], 0, 19, [100, 100])) is null &&
                ReferenceEquals(previous, battle.View) && Values().SequenceEqual(new uint[] { 0, 81, 96 }),
                "有资源目录时错误长度695整批拒绝，既有HP及已死集合保持，不猜索引");
            Kill(1002, 3);
            source.Move(source.Snapshot.Identity, Guid.NewGuid(), second.Position);
            source.CompleteLoading(source.Snapshot.Identity, Guid.NewGuid());
            battle.ObserveLukeRun(source.Snapshot.Identity.InstanceId, [(actors[0], source.Snapshot.Identity)], second.Id, second, source);
            Report([67, 100, 100]);
            That(Values().SequenceEqual(new uint[] { 67, 100, 100 }),
                "后续房间同模板实际新生成活演员解除旧死亡锁存，可正常回血，不把未来未加载支路提前算活");
            Kill(1500, 4);
            source.Move(source.Snapshot.Identity, Guid.NewGuid(), boss.Position);
            source.CompleteLoading(source.Snapshot.Identity, Guid.NewGuid());
            battle.ObserveLukeRun(source.Snapshot.Identity.InstanceId, [(actors[0], source.Snapshot.Identity)], boss.Id, boss, source);
            That(Values().SequenceEqual(new uint[] { 0, 100, 100 }), "已提交的同模板新演员死亡后，再过无该模板的新房仍保留零值");
            Report([100, 100, 100]);
            That(Values().SequenceEqual(new uint[] { 0, 100, 100 }), "换房695重读默认100后，只有真实已死项仍0");
            Kill(2000, 5);
            That(Values().SequenceEqual(new uint[] { 0, 0, 100 }), "普通怪物账本不伪造PASSIVE物件死亡");
            That(battle.CompleteLukeDungeon([(actors[0], source.ClearFact!)]) is not null && Values().SequenceEqual(new uint[] { 0, 0, 0 }),
                "真实Run清图事实才将剩余物件监控项终态清零");
            var old = source;
            battle.ReleaseDungeon(actors[0], old.Snapshot.Identity.InstanceId);
            source = Create(); Install(source); Report([99, 100, 50]);
            That(Values().SequenceEqual(new uint[] { 99, 100, 50 }) &&
                battle.RecordLukeNamedDeath(actors[0], old.Snapshot.Identity, old, 1001) is null,
                "新Run独立监控死亡集合，旧Run已提交死亡不能覆盖本次活目标");
            battle.ReleaseDungeon(actors[0], source.Snapshot.Identity.InstanceId);

            SinglePlayerDungeonRun Create()
            {
                var entry = new DungeonEntryPlan(actors[0].Character, 1, 10, 0, byte.MaxValue, 0, maze, start, boss);
                var route = new DungeonFixedRoute([Plan(start, 1000, (100, 100, 400)), Plan(second, 1500, (100, 0, 0)),
                    Plan(boss, 2000, (200, 0, 0)), Plan(unused, 3000, (100, 0, 0))],
                    [new(start.Position, second.Position), new(second.Position, boss.Position), new(start.Position, unused.Position)]);
                That(SinglePlayerDungeonRun.TryCreate(entry, 1, 1, route, authority, out var value, out _), "监控来源沿正式Run规划生成");
                value!.CompleteLoading(value.Snapshot.Identity, Guid.NewGuid());
                return value;
            }
            DungeonMonsterPlan Plan(DungeonMap room, ushort key, (int First, int Second, int Third) ids)
            {
                int[] templates = new[] { ids.First, ids.Second, ids.Third }.Where(id => id != 0).ToArray();
                var monsters = templates.Select(id => new DungeonRoomMonster(id, [id, 0, 3, 100, 100, 0, 1, 1],
                    "[fixed]", room == boss ? "[boss]" : "[normal]", "monster/fixture-monitor.mob")).ToArray();
                return DungeonMonsterPlan.FromRoom(new(room, monsters, [], []), actors[0].Character, key);
            }
            void Install(SinglePlayerDungeonRun run)
            {
                using var reservation = battle.ReserveDungeon(new(battle.Instance, 0, 1, RaidKind.Luke), 10,
                    [(actors[0], run.Snapshot.Identity)], mazeOrdinal: 0)!;
                That(reservation is not null, "监控绑定原Run及当前maze"); reservation!.Install();
                battle.ObserveLukeRun(run.Snapshot.Identity.InstanceId, [(actors[0], run.Snapshot.Identity)], start.Id, start);
            }
            void Kill(ushort key, long sequence)
            {
                var death = source.PrepareConfirmedDeath(authority.Death(source.Snapshot.Identity, key, sequence)).Pending!;
                That(death is not null, "监控死亡先由原战斗能力准备"); source.ConfirmCommittedDeath(death!);
                battle.RecordLukeNamedDeath(actors[0], source.Snapshot.Identity, source, key);
            }
            void Report(uint[] values) => That(battle.ReportStatusHp(actors[0], source.Snapshot.Identity,
                new(1, [actors[0].Character], 0, 17, [.. values])) is not null, "监控报告严格按资源原序进入展示");
            ImmutableArray<uint> Values() => battle.StatusSnapshot(battle.View).Single().Values;
        }

        void FinalizeStatusHp()
        {
            var program = quiet with { Symbols = quiet.Symbols.Add("[other hp]", 701),
                Phases = quiet.Phases.SetItem(0, quiet.Phases[0] with { Dungeons = [
                    new(10, RaidDungeonState.Open, "[hp]", 3, 1),
                    new(11, RaidDungeonState.Open, "[other hp]", 3, 1)] }) };
            var battle = Battle(program);
            var first = Bindings(0); var other = Bindings(4);
            Install(10, 1, first); Install(11, 2, other);
            Report(first, 1, 0x12345678, [100, 100]);
            Report(other, 2, 19, [88]);
            Report(first, 1, 0x12345678, [0, 0]);
            That(!Status(10).Cleared && battle.View.Symbols["[hp]"] == 3 &&
                first.All(row => !battle.HasDungeonContribution(row.Actor, row.Identity.InstanceId)),
                "HP零只是展示，不推动权威清图、通关次数或参与资格");
            Report(first, 1, 0x12345678, [73, 41]);
            var facts = Facts(first);
            That(battle.CompleteLukeDungeon(facts[..3]) is null && Status(10).Values.SequenceEqual(new uint[] { 73, 41 }),
                "未完整提交全员事实时不能提前清除双目标血条");
            That(battle.CompleteLukeDungeon(facts) is not null && Status(10) is { Cleared: true, Context: 0x12345678 } completed &&
                completed.Values.SequenceEqual(new uint[] { 0, 0 }) && Status(11).Values.SequenceEqual(new uint[] { 88 }),
                "真实清图仅将本Run既有目标原序投影为零，Context和另一分队HP保持");
            var expected = DfoServer.Testing.TcpPeer.Build(writer =>
            {
                writer.Write((byte)1); writer.Write((ushort)1); writer.Write((byte)first.Length);
                foreach (var row in first.OrderBy(row => row.Actor.Character)) writer.Write(row.Actor.Character);
                writer.Write(0u); writer.Write(0x12345678u); writer.Write((byte)2); writer.Write(0u); writer.Write(0u);
            });
            Bytes(RaidCombatPackets.StatusHp([Status(10)]), expected,
                "634保留分队/成员/币数/Context及双目标列表形状，红条与type4蓝条共用真实清图零百分比");
            var clearedView = battle.View;
            That(battle.ReportStatusHp(first[0].Actor, first[0].Identity,
                new(1, [.. first.Select(row => row.Actor.Character)], 0, 999, [100, 100])) is null &&
                ReferenceEquals(clearedView, battle.View) && Status(10).Context == 0x12345678 &&
                Status(10).Values.SequenceEqual(new uint[] { 0, 0 }),
                "清图后的迟到695不能恢复旧100百分比、替换Context或产生新投影版本");
            That(battle.CompleteLukeDungeon(facts) is null && ReferenceEquals(clearedView, battle.View),
                "清图重复不再改变HP或版本");
            battle.ReleaseDungeon(first[0].Actor, first[0].Identity.InstanceId);
            That(Status(10).Members.Length == 3 && Status(10).ClearedMembers.Length == 4 &&
                Status(10).Values.SequenceEqual(new uint[] { 0, 0 }),
                "部分成员退场仍保留原目标形状的零血条，不回到未知或默认满条");
            var survivors = first.Skip(1).Select(row => (row.Actor, Identity: row.Identity with { Epoch = row.Identity.Epoch + 1 })).ToArray();
            battle.ObserveLukeRun(first[0].Identity.InstanceId, survivors, map.Id, map);
            That(Status(10).Values.SequenceEqual(new uint[] { 0, 0 }),
                "已清图Run迟到地图回调不能清除终态目标形状");
            foreach (var row in first.Skip(1)) battle.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
            That(battle.StatusSnapshot(battle.View).All(row => row.Dungeon != 10),
                "最后一人离开移除Run及HP终态，不保留无限目标历史");

            var replacement = Bindings(0);
            Install(10, 1, replacement);
            That(Status(10) is { Cleared: false, Context: 0 } && Status(10).Values.IsEmpty,
                "新Run无报告时保持未知列表，不继承上次清图零值或猜目标数量");
            That(battle.ReportStatusHp(first[0].Actor, first[0].Identity,
                new(1, [.. first.Select(row => row.Actor.Character)], 0, 111, [100, 100])) is null,
                "已移除Run的旧报告不能污染新入场");
            Report(replacement, 1, 23, [62]);
            That(Status(10).Values.SequenceEqual(new uint[] { 62 }) && Status(10).Context == 23,
                "新Run可按实际新报告重新建立独立目标形状和Context");
            var moved = replacement.Select(row => (row.Actor, Identity: row.Identity with { Epoch = row.Identity.Epoch + 1 })).ToArray();
            battle.ObserveLukeRun(replacement[0].Identity.InstanceId, moved, map.Id, map);
            That(Status(10).Values.IsEmpty && Status(10).Context == 0,
                "未清图正式换房仍丢弃旧房HP，不能挪用旧房目标形状");
            That(battle.CompleteLukeDungeon(Facts(moved)) is not null && Status(10).Cleared && Status(10).Values.IsEmpty && Status(10).Context == 0,
                "未知HP清图保留空列表与未知Context，不捏造单目标或双目标百分比");
            foreach (var row in replacement) battle.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
            foreach (var row in other) battle.ReleaseDungeon(row.Actor, row.Identity.InstanceId);

            void Install(uint dungeon, byte squad, (RaidActor Actor, DungeonRunIdentity Identity)[] rows)
            {
                using var reservation = battle.ReserveDungeon(new(battle.Instance, 0, squad, RaidKind.Luke), dungeon, rows)!;
                That(reservation is not null, "终态HP测试沿正式Run预留及安装"); reservation!.Install();
                battle.ObserveLukeRun(rows[0].Identity.InstanceId, rows, map.Id, map);
            }
            void Report((RaidActor Actor, DungeonRunIdentity Identity)[] rows, ushort squad, uint context, uint[] values) =>
                That(battle.ReportStatusHp(rows[0].Actor, rows[0].Identity,
                    new(squad, [.. rows.Select(row => row.Actor.Character)], 0, context, [.. values])) is not null,
                    "当前未清图Run接纳真实HP展示");
            RaidRunDisplay Status(uint dungeon) => battle.StatusSnapshot(battle.View).Single(row => row.Dungeon == dungeon);
            (RaidActor Actor, DungeonClearFact Fact)[] Facts((RaidActor Actor, DungeonRunIdentity Identity)[] rows) =>
                rows.Select(row => (row.Actor, new DungeonClearFact(row.Identity, 10, [Guid.NewGuid()]) { ClearMap = map })).ToArray();
        }

        void ObjectiveGenerations()
        {
            RaidClause Change(string key) => new("[on change symbol]", 0, null, key, null, null, []);
            RaidClause If(int value) => new("[if]", 0, null, "[control]", null, null, [value]);
            RaidClause Set(string key, int value, bool add = false) => new("[set]", 0, null, key, null, null, [value])
                { Operator = add ? "[+]" : null };
            RaidClause State(RaidDungeonState state) => new("[set dungeon state]", 0, 10, null, state, null, []);
            var timer = new RaidTimer(1, 10);
            var symbols = quiet.Symbols.Add("[control]", 8).Add("[entered]", 9).Add("[maps]", 10).Add("[clears]", 11);
            var program = quiet with { Symbols = symbols, Phases = quiet.Phases.SetItem(0, quiet.Phases[0] with
            {
                Dungeons = [new(10, RaidDungeonState.Open, "[hp]", 3, 4)],
                Rules = [
                    new([new("[on enter dungeon]", 0, 10, null, null, null, [])], [Set("[entered]", 1, true)]),
                    new([new("[on enter map]", 0, null, null, null, null, []) { MapId = 77 }], [Set("[maps]", 1, true)]),
                    new([Change("[control]"), If(1)], [State(RaidDungeonState.Hide)]),
                    new([Change("[control]"), If(2)], [State(RaidDungeonState.Open)]),
                    new([Change("[control]"), If(3)], [State(RaidDungeonState.Open)]),
                    new([Change("[control]"), If(4)], [new("[set timer]", 0, null, null, null, timer, [1, 10, 10])]),
                    new([Change("[control]"), If(5)], [new("[reset timer]", 0, null, null, null, timer, [1, 10])]),
                    new([new("[on change dungeon state]", 0, 10, null, null, null, []),
                        new("[check dungeon state]", 0, 10, null, RaidDungeonState.Clear, null, [])], [Set("[clears]", 1, true)])]
            }) };
            var state = Battle(program);
            That(state.SymbolSnapshot(state.View).Single(row => row.Id == program.Symbols["[hp]"]).Value == 3,
                "卢克初始血条投影直接按领域剩余HP显示为满格3");
            for (int pass = 1; pass <= 3; pass++)
            {
                var rows = Bindings(0);
                using (var reservation = state.ReserveDungeon(new(state.Instance, 0, 1, RaidKind.Luke), 10, rows)!) reservation.Install();
                state.ObserveLukeRun(rows[0].Identity.InstanceId, rows);
                state.ObserveLukeRun(rows[0].Identity.InstanceId, rows, 77);
                long revision = state.View.Revision;
                That(state.ObserveLukeRun(rows[0].Identity.InstanceId, rows, 77) is null && state.View.Revision == revision &&
                    state.View.Symbols["[entered]"] == pass && state.View.Symbols["[maps]"] == pass,
                    "正式Enter与Map每Run/epoch一次，重复同步不重复算术");
                if (pass == 3)
                {
                    var nextRoom = rows.Select(row => (row.Actor, Identity: row.Identity with { Epoch = row.Identity.Epoch + 1 })).ToArray();
                    state.ObserveLukeRun(rows[0].Identity.InstanceId, nextRoom, 77);
                    long roomRevision = state.View.Revision;
                    state.ObserveLukeRun(rows[0].Identity.InstanceId, nextRoom.Reverse().ToArray(), 77);
                    That(state.View.Symbols["[maps]"] == pass + 1 && state.View.Revision == roomRevision,
                        "同Run下一权威房间epoch可再次触发，换回调队长/重复全员回调不再触发");
                }
                var facts = rows.Select(row => (row.Actor, Fact: new DungeonClearFact(
                    pass == 3 ? row.Identity with { Epoch = row.Identity.Epoch + 1 } : row.Identity,
                    10, [Guid.NewGuid()]) { ClearMap = map })).ToArray();
                state.CompleteLukeDungeon(facts);
                That(state.SymbolSnapshot(state.View).Single(row => row.Id == program.Symbols["[hp]"]).Value == 3 - pass,
                    "原生血条按剩余次数递减显示，清一次剩余2格而非显示已完成1次");
                That(state.View.Symbols["[hp]"] == 3 - pass && state.View.Symbols["[clears]"] == (pass == 3 ? 1 : 0) &&
                    state.View.Dungeons[10] == (pass == 3 ? RaidDungeonState.Clear : RaidDungeonState.Open),
                    "HP3按不同共享Run扣1，四份角色事实不扣4，第三次才触发Clear");
                revision = state.View.Revision;
                That(state.CompleteLukeDungeon(facts) is null && state.View.Revision == revision, "清图重放不重复HP或加法");
                if (pass == 1)
                {
                    Control(3);
                    That(state.View.Symbols["[hp]"] == 2 && state.View.DungeonGenerations[10] == 1,
                        "重复Open不恢复剩余HP或续目标代");
                }
                foreach (var row in rows) state.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
            }
            Control(2);
            That(state.View.Symbols["[hp]"] == 3 && state.View.DungeonGenerations[10] == 2, "Clear重新Open恢复资源HP且推进目标代");
            That(state.SymbolSnapshot(state.View).Single(row => row.Id == program.Symbols["[hp]"]).Value == 3,
                "目标重新开放时原生血条恢复满格剩余HP 3");
            var old = Bindings(0);
            using (var reservation = state.ReserveDungeon(new(state.Instance, 0, 1, RaidKind.Luke), 10, old)!) reservation.Install();
            Control(1);
            var hidden = state.View;
            state.ObserveLukeRun(old[0].Identity.InstanceId, old, 77);
            var stale = old.Select(row => (row.Actor, Fact: new DungeonClearFact(row.Identity, 10, [Guid.NewGuid()]) { ClearMap = map })).ToArray();
            That(state.CompleteLukeDungeon(stale) is not null && ReferenceEquals(hidden, state.View) &&
                old.All(row => state.HasDungeonContribution(row.Actor, row.Identity.InstanceId)),
                "Hide后旧Run只能记录已提交参与，不能改回Clear或执行Enter/Map");
            Control(2);
            That(state.View.DungeonGenerations[10] == 3 && state.View.Symbols["[hp]"] == 3 &&
                state.ReserveDungeon(new(state.Instance, 0, 2, RaidKind.Luke), 10, Bindings(4)) is null,
                "重开不能绕旧Run占用制造第三个分队实例");
            foreach (var row in old) state.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
            Control(4);
            long generation = state.View.TimerGenerations[timer];
            Control(5); Control(4);
            That(state.ExpireLukeTimer(state.Instance, timer, generation) is null && state.View.Timers.ContainsKey(timer),
                "RESET后重设timer的新generation不被旧deadline取消");
            That(state.ExpireLukeTimer(state.Instance, timer, state.View.TimerGenerations[timer]) is not null && !state.View.Timers.ContainsKey(timer),
                "当前timer代恰好消费一次");
            Control(5);
            That(!state.View.Timers.ContainsKey(timer), "未设置timer的RESET幂等取消");

            var overflow = Battle(program);
            overflow.SetMechanism(overflow.Instance, overflow.View.Revision, "[entered]", int.MaxValue);
            var overflowActors = Bindings(0);
            using (var reservation = overflow.ReserveDungeon(new(overflow.Instance, 0, 1, RaidKind.Luke), 10, overflowActors)!) reservation.Install();
            var originalView = overflow.View;
            Reject<OverflowException>(() => overflow.ObserveLukeRun(overflowActors[0].Identity.InstanceId, overflowActors),
                "加法溢出明确拒绝而非整数环回");
            That(ReferenceEquals(overflow.View, originalView), "失败求值不发布部分符号结果");
            overflow.SetMechanism(overflow.Instance, overflow.View.Revision, "[entered]", 0);
            overflow.ObserveLukeRun(overflowActors[0].Identity.InstanceId, overflowActors);
            That(overflow.View.Symbols["[entered]"] == 1, "求值失败未提前消费Run事件，原实例可恢复");

            var terminalProgram = program with { Phases = program.Phases.SetItem(0, program.Phases[0] with
            { Dungeons = [new(10, RaidDungeonState.Open, "[hp]", 1, 4)],
                Rules = program.Phases[0].Rules.Add(new(
                    [new("[on change dungeon state]", 80, 10, null, null, null, []),
                     new("[check dungeon state]", 81, 10, null, RaidDungeonState.Clear, null, [])],
                    [new("[clear phase]", 82, null, null, null, null, [])])) }) };
            var terminal = Battle(terminalProgram);
            terminal.SetMechanism(terminal.Instance, terminal.View.Revision, "[control]", 4);
            long expiredGeneration = terminal.View.TimerGenerations[timer];
            var ending = Bindings(0);
            using (var reservation = terminal.ReserveDungeon(new(terminal.Instance, 0, 1, RaidKind.Luke), 10, ending)!) reservation.Install();
            terminal.CompleteLukeDungeon(ending.Select(row => (row.Actor,
                Fact: new DungeonClearFact(row.Identity, 10, [Guid.NewGuid()]) { ClearMap = map })).ToArray());
            That(terminal.HasPendingTransition && terminal.View.State == AntonRaidBattleState.Fighting &&
                terminal.View.Timers.IsEmpty && terminal.View.TimerGenerations.IsEmpty &&
                terminal.ExpireLukeTimer(terminal.Instance, timer, expiredGeneration) is null,
                "逻辑ClearPhase候选形成即停止旧timer，不等四名成员全部回城");
            foreach (var row in ending) terminal.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
            That(terminal.View.State == AntonRaidBattleState.Reward && terminal.View.Timers.IsEmpty,
                "旧Run退出只提交Reward，不恢复已停止timer");

            var phaseProgram = program with { Phases = program.Phases
                .SetItem(0, program.Phases[0] with { Rules = program.Phases[0].Rules.Add(new(
                    [Change("[control]"), If(9)], [new("[clear phase]", 83, null, null, null, null, [])])) })
                .SetItem(1, program.Phases[1] with { Rules = [new([], [new("[set timer]", 84, null, null, null, timer, [1, 10, 10])])] }) };
            // 无在线actor的纯解释器阶段测试，不代替真实Runtime领奖。
            var phases = new AntonRaidBattle(phaseProgram, kind: RaidKind.Luke);
            phases.SetMechanism(phases.Instance, phases.View.Revision, "[entered]", 77);
            phases.SetMechanism(phases.Instance, phases.View.Revision, "[control]", 4);
            long oldPhaseTimer = phases.View.TimerGenerations[timer];
            phases.SetMechanism(phases.Instance, phases.View.Revision, "[control]", 9);
            phases.AdvanceAfterRewards(phases.Instance, phases.View.Revision);
            That(phases.View.Phase == 1 && phases.View.Symbols["[entered]"] == 77 &&
                phases.View.TimerGenerations[timer] > oldPhaseTimer &&
                phases.ExpireLukeTimer(phases.Instance, timer, oldPhaseTimer) is null,
                "symbol跨phase保存，timer键可引用其它phase的DGN且generation不回退");
            That(phases.DungeonSnapshot(phases.View).Single(row=>row.Id==10).State==RaidDungeonState.Hide &&
                phases.DungeonSnapshot(phases.View).Single(row=>row.Id==20).State==RaidDungeonState.Open,
                "新phase快照显式隐藏上一phase图，完整重同步不留旧Open");

            var departureProgram = program with { Phases = program.Phases.SetItem(0, program.Phases[0] with
            { Rules = program.Phases[0].Rules.Add(new(
                [new("[on giveup dungeon]", 90, 10, null, null, null, [])],
                [Set("[maps]", 1, true), new("[reset sanctum object]", 91, 10, null, null, null, [10])]))
                .Add(new([new("[phase end]", 92, null, null, null, null, [0])],
                    [new("[fail phase]", 93, null, null, null, null, [])])) }) };
            var departing = Battle(departureProgram);
            var leaving = Bindings(0);
            using (var reservation = departing.ReserveDungeon(new(departing.Instance, 0, 1, RaidKind.Luke), 10, leaving)!) reservation.Install();
            foreach (var row in leaving.Take(3)) departing.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
            That(departing.View.Deferred.IsEmpty && departing.View.Symbols["[maps]"] == 0,
                "部分成员离开不是整Run放弃，不提前重置对象");
            departing.ReleaseDungeon(leaving[3].Actor, leaving[3].Identity.InstanceId);
            var abandoned = departing.View;
            foreach (var row in leaving) departing.ReleaseDungeon(row.Actor, row.Identity.InstanceId);
            That(ReferenceEquals(abandoned, departing.View) && abandoned.Symbols["[maps]"] == 1 &&
                abandoned.Deferred[91].Tag == "[reset sanctum object]",
                "最后成员正式放弃只接纳一次，未知对象行为有界保留而非假执行");
            That(departing.CompleteDeferred(departing.Instance, abandoned.Revision, 91, 10) is null &&
                ReferenceEquals(abandoned, departing.View), "对象重置不能误入随机孵化场完成分支");
            That(departing.EndLukePhase(departing.Instance, 1) is null, "非当前phase的deadline拒绝");
            departing.EndLukePhase(departing.Instance, 0);
            var failed = departing.View;
            That(failed.PhaseExpired && failed.Deferred.IsEmpty && failed.Timers.IsEmpty &&
                failed.Dungeons.Values.All(value=>value==RaidDungeonState.Hide) &&
                departing.CompleteDeferred(departing.Instance, failed.Revision, 93, 10) is null &&
                departing.EndLukePhase(departing.Instance, 0) is null &&
                departing.ReserveDungeon(new(departing.Instance, 0, 1, RaidKind.Luke), 10, Bindings(0)) is null,
                "资源FAIL提交原失败退场事实并封图清计时，不发猜测失败包、不允许重新入图或重复终结");

            void Control(int value) => state.SetMechanism(state.Instance, state.View.Revision, "[control]", value);
        }

        AntonRaidBattle Battle(RaidScript definition)
        {
            var value = new AntonRaidBattle(definition, kind: RaidKind.Luke);
            foreach (var actor in actors) That(value.JoinStart(actor), "同一Battle登记当前八名actor");
            return value;
        }
        (RaidActor Actor, DungeonRunIdentity Identity)[] Bindings(int first)
        {
            var instance = Guid.NewGuid();
            return actors.Skip(first).Take(4).Select(actor => (actor, new DungeonRunIdentity(actor.Character, 0, 1, instance, 1))).ToArray();
        }
    }

    sealed class MonitorAuthority : DungeonCombatAuthority
    {
        internal ConfirmedDungeonMonsterDeath Death(DungeonRunIdentity identity, ushort key, long sequence) =>
            ConfirmDeath(identity, Guid.NewGuid(), key, sequence);
    }
}
