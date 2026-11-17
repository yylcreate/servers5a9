using System.Collections.Immutable;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Characters;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    internal PublicCharacterSnapshot? PublicAccountSupport(FormalDungeonReceipt scene, ushort characterId) =>
        owner.Execute<PublicCharacterSnapshot?>(() =>
        {
            if (Phase != SessionPhase.Dungeon || !CanPublishNativeScene(scene) ||
                ChannelEntry is not { } channel || characterId == Selected?.Id ||
                DungeonSupportParty.FindCharacter(scene.SupportMembers, characterId) is not { } source ||
                formalDungeon is not { } dungeon ||
                !dungeon.Run.PartyCompanions().Any(actor => ReferenceEquals(actor.AccountSupport, source))) return null;
            var identity = channel.Identity;
            bool Current() => owner.IsCurrent && Ready && Phase == SessionPhase.Dungeon &&
                SelectionEpoch == scene.SelectionEpoch && owner.Generation == scene.Generation &&
                Selected?.Id == scene.Character.Id && ChannelEntry?.Identity == identity &&
                ReferenceEquals(formalDungeon, dungeon) && CanPublishNativeScene(scene);
            return new(source.Character, identity, SessionPhase.Dungeon, source.AdventureLevel,
                source.AdventureName, source.PremiumPcRoom, Current, Current)
                { ReturningAdventurerType = source.ReturningAdventurerType };
        });

    // 调用者持有本人的owner，按稳定ID找本账号真实角色，不接受另一个账号的槽号或资料。
    internal ImmutableArray<AccountSupportCharacter>? CaptureAccountSupportCharacters(
        ImmutableArray<ushort> characterIds, SkillLearningCatalog skills, CharacterStatComputer stats,
        DfoServer.GameWorld.Items.CollectBoxCatalog boxes)
    {
        var capturedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var capturedPcRoom = PremiumPcRoom;
        ushort capturedReturning = debugSettings?.AdventurerBenefits?.ReturningUntil(owner.Account,
            capturedAt.ToUnixTimeSeconds()) > 0 ? (ushort)1 : (ushort)0;
        var guildSources = ImmutableDictionary<ushort, ImmutableArray<DfoServer.Game.Guild.GuildBenefit>>.Empty;
        var capture = owner.Execute(() =>
        {
            Character? expected = Ready && Phase is SessionPhase.Town or SessionPhase.MapSelect ? Selected : null;
            if (expected is null || accountSupportGuildEconomy is null || accountSupportGuildNpcs is null ||
                characterIds.IsDefault || characterIds.Length > 3 ||
                characterIds.Contains(expected.Id) || characterIds.Distinct().Count() != characterIds.Length)
                return (Expected: (Character?)null, Epoch: SelectionEpoch, Characters: ImmutableArray<Character>.Empty, Adventure: 0, AdventureName: "");
            var roster = repository.ListRoster(owner).ToDictionary(row => row.Id);
            var characters = ImmutableArray.CreateBuilder<Character>(characterIds.Length);
            var guilds = guildSources.ToBuilder();
            foreach (ushort id in characterIds)
            {
                if (!roster.TryGetValue(id, out var row)) return (Expected: (Character?)null, Epoch: SelectionEpoch, Characters: ImmutableArray<Character>.Empty, Adventure: 0, AdventureName: "");
                var character = repository.LoadCharacter(owner, row.Slot);
                if (character.Id != row.Id || character.Slot != row.Slot || character.Name != row.Name ||
                    character.Job != row.Job || character.GrowType != row.GrowType || character.Level != row.Level)
                    return (Expected: (Character?)null, Epoch: SelectionEpoch, Characters: ImmutableArray<Character>.Empty, Adventure: 0, AdventureName: "");
                characters.Add(character);
                guilds.Add(character.Id, accountSupportGuildEconomy.CaptureCombatBenefits(owner, character.Id,
                    capturedAt.ToUnixTimeSeconds(), accountSupportGuildNpcs));
            }
            guildSources = guilds.ToImmutable();
            return (Expected: (Character?)expected, Epoch: SelectionEpoch, Characters: characters.MoveToImmutable(), Adventure: ReadAdventureLevel(),
                AdventureName: ReadAdventureName());
        });
        if (capture.Expected is null) return null;
        // 旧技能初始化及CHR属性目录解析均在owner外完成，不长时间占用同账号命令。
        var snapshots = ImmutableArray.CreateBuilder<AccountSupportCharacter>(capture.Characters.Length);
        foreach (var character in capture.Characters)
        {
            if (AccountSupportCharacter.Capture(character, skills.Get) is not { } snapshot) return null;
            if(debugSettings?.SupportProfiles.AccountAutomatic.TryGetValue(DungeonCompanion.BaseId(snapshot.AiKind),out var automatic)!=true)return null;
            var active=snapshot.Character.Learning.Trees.Single(tree=>tree.Context==snapshot.Character.Learning.ActiveContext);
            snapshots.Add(snapshot with { Attributes = stats.Compute(snapshot.Character), AdventureLevel = capture.Adventure, CapturedAt = capturedAt,
                AdventureName = capture.AdventureName, PremiumPcRoom = capturedPcRoom, ReturningAdventurerType = capturedReturning,
                GrowthEquipment = AccountSupportCharacter.GrowthEquipmentFor(character, contracts, capturedAt.ToUnixTimeSeconds()),
                GuildBenefits = guildSources[character.Id],
                AutomaticSkills=[..automatic.Where(id=>active.Skills.Any(skill=>skill.Id==id && skill.Level>0))],
                CollectBoxes=boxes.Entries });
        }
        return owner.Execute<ImmutableArray<AccountSupportCharacter>?>(() =>
            ReferenceEquals(Selected, capture.Expected) && SelectionEpoch == capture.Epoch &&
            Phase is SessionPhase.Town or SessionPhase.MapSelect ? snapshots.MoveToImmutable() : null);
    }
}
