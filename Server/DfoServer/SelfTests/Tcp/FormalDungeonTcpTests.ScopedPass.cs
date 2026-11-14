using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Skills;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class FormalDungeonTcpTests
{
    public static async Task RunScopedHellPassAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "scoped-hell-pass"), resources: resources);
        await fixture.StartAsync();
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        foreach (int dungeon in new[] { 190, 310, 291100308, 7539, 7191 })
        {
            bool allowed = dungeon is 190 or 310;
            var (done, position) = DungeonEntryCostTests.Selection(resources.Towns, dungeon);
            var area = resources.Towns.Areas[(position.Town, position.Area)];
            var world = resources.Towns.DungeonMaps[area.DungeonWorldMap!.Value];
            That(!done.Overlaps(world.HellLegendQuests), "普通深渊夹具不移除城镇和边界必需前置任务");
            done.UnionWith(resources.Quests.All.Select(quest => quest.Id));
            // 本组验证普通深渊抵料；沿已有普通掉落夹具策略，不完成独立星空前置。
            done.ExceptWith(world.HellLegendQuests);
            Character created;
            using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
            {
                var candidate = CharacterCreation.Prepare("Scope" + dungeon % 10000, resources.Characters.Get(0), position, position, resources.Learning.Get);
                var repository = new CharacterRepository(fixture.Database, resources.Quests);
                created = repository.Create(owner, candidate with
                {
                    Level = 95, AcceptedStoryLevel = 95, CompletedQuests = [.. done],
                    InitialLearning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                        { Experience = growth.GetLevelStartExperience(95) }, resources.Learning)
                });
                var items = resources.ItemResources;
                var inventory = new InventoryService(items.Items, items.GoldLimits, items.EpicPieces);
                var grant = inventory.Grant(created, [new(10161613, 2), new(3330, 60), new(10305821, 4)]);
                That(grant.Accepted, "受限券TCP夹具必须成功发放真实门票及回退材料");
                created = InventoryService.Commit(repository, owner, created, grant);
            }
            using var peer = Open(fixture);
            peer.Select(created.Slot, prepared: true, resumeTown: true, room: false);
            SelectMap(peer, incompleteHellQuest: false,
                daybreakRemaining: dungeon is 291100308 or 7191 ? (byte)2 : null);
            byte[] request = Selection(dungeon == 7539 ? (byte)2 : (byte)4);
            BinaryPrimitives.WriteUInt32LittleEndian(request, (uint)dungeon);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(16), 0);
            request[7] = 1;
            peer.Send(16, request);
            That(U32(peer.Expect(0, 28).Body) == dungeon, "受限券测试沿真实16进入所选图");
            peer.Expect(0, 29); peer.Expect(0, 14); peer.Barrier();
            long passCount = CountItem(peer.Id, 10161613), invitations = CountItem(peer.Id, 3330);
            That(passCount == (allowed ? 1 : 2) && (allowed ? invitations == 60 : invitations < 60),
                "寂静城和地轨扣斗鬼不扣邀请函，哈林、inferno及cosmo不消费斗鬼");
            string before = fixture.Snapshot();
            peer.Send(16, request); peer.Barrier();
            That(fixture.Snapshot() == before, "加载中重复16不重扣受限券或邀请函");
            Load(peer);
        }
        long CountItem(ushort character, int item) => Convert.ToInt64(fixture.Query(
            "SELECT coalesce(sum(json_extract(item_core,'$.Value')),0) FROM character_inventory_items WHERE character_id=$p0 AND json_extract(item_core,'$.ItemId')=$p1",
            character, item).Single()[0]);
    }
}
