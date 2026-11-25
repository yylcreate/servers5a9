using System.Collections.Immutable;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Characters;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Infrastructure;
using DfoServer.Network.Projection;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;
using DfoServer.GameWorld.Items;

namespace DfoServer.Network.Handlers;

internal sealed partial class CharacterHandler(CharacterCatalog characters, TownProjection projection, ServerLog log, GoldLimitCatalog goldLimits,
    SkillLearningCatalog? learning = null, TutorialCatalog? tutorials = null, AdventureProjection? adventure = null,
    ExpertJobScriptCatalog? expertJobs = null, AdventureWeeklyProjection? weekly = null,
    AvatarPresetProjection? avatarPresets = null, AvatarPresetService? avatarPresetService = null,
    DfoServer.Game.Session.OnlineSessionDirectory? online = null, SocialProjection? social = null,
    DfoServer.Game.Pvp.PvpPrivateCharacterService? privateCharacters = null,
    GuildContributionProjection? guildContribution = null, TagEvildomProjection? tagEvildom = null,
    TimeProvider? time = null, DfoServer.Game.Pvp.PvpArenaService? arena = null,
    DfoServer.Game.Pvp.PvpTotalTeamService? totalTeams = null,
    DfoServer.Game.Dungeons.IEvildomWarRewardStore? warRewards = null,
    DfoServer.Game.Dungeons.PartyDungeonService? partyDungeons = null,
    DfoServer.GameWorld.Dungeons.EvildomWarCatalog? warCatalog = null,
    DfoServer.Game.Dungeons.EvildomWarRewardPolicy? warPolicy = null,
    ImperialArenaProjection? imperialArena = null, RaidHandler? raids = null,
    PvpTotalTeamProjection? totalTeamProjection = null, PvpMissionProjection? pvpMissions = null,
    DfoServer.Game.Pvp.PvpMissionBook? missionBook = null, ItemCatalog? renameItems = null,
    SelectionContentsProjection? selectionContents = null, Strongway2019Projection? strongway2019 = null,
    BattlePassProjection? battlePass = null, InventoryProjection? inventoryProjection = null) : IGameCommandModule
{
    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.SELECT_CHARACTER, SelectAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.CHECK_DOUBLE_CHARACTER_NAME, CheckNameAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.CREATE_CHARACTER, CreateAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.CHECK_PVP_PRIVATE_CHARACTER, CheckPvpPrivateAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.DELETE_CHARACTER, DeleteAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.CHANGE_CHARAC_SLOT, ChangeSlotAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.GET_USERINFO, RosterAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.REQUEST_ALL_SERVER_CHARACINFO, AllServerRosterAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.CHARAC_VIEW_HIDDEN_CHARAC_INFO, HiddenRosterAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.CONTENTS_PLAY_INFO, ContentsAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.STORY_DIGEST_UPDATE, StoryDigestAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.USE_RENAME_CARD, UseRenameCardAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.CHANGE_CHARAC_NAME, RenameCharacterAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.CHARACTER_STATUS, CharacterStatusAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.GET_GROWTHCAPSULE, GetGrowthCapsuleAsync, nameof(CharacterHandler));
        commands.Register(CmdPacketType.CHANGE_PVP_PRIVATE_TO_NOMAL, ChangePvpPrivateToNormalAsync, nameof(CharacterHandler));
    }

    async Task<CommandResult> ChangePvpPrivateToNormalAsync(GameConnectionContext context, Packet request)
    {
        var (converted, stripResult) = request.Body.Length == 0 && !context.BlocksTownActions
            ? context.Session.ConvertSelectedPvpPrivateToNormal(renameItems)
            : default;
        if (converted is null)
        {
            await context.Reply(CmdPacketType.CHANGE_PVP_PRIVATE_TO_NOMAL, [0, 19, 0], "pvp_private_convert_rejected");
            return CommandResult.Handled;
        }
        await context.Reply(CmdPacketType.CHANGE_PVP_PRIVATE_TO_NOMAL, [1], "pvp_private_converted");
        if (stripResult is { Accepted: true, Plan.Changed: true } && inventoryProjection is not null)
            await inventoryProjection.RefreshAsync(context, stripResult);
        if (stripResult is not { Accepted: true, Plan.Changed: true } || inventoryProjection is null ||
            !stripResult.Plan.ChangedSlots.Any(slot => slot.List == DfoServer.Game.Inventory.Models.InventoryListType.Equipment))
        {
            projection.Refresh(context);
            await context.Notify(NotiPacketType.USERINFO, TownPackets.Actor(converted, context.Session.ReadPvpGrade(converted), context.Channel,
                adventureName: context.Session.ReadAdventureName(), premiumPcRoom: context.Session.PremiumPcRoom, returningAdventurerType: context.Session.ReturningAdventurerType, marriage: context.MarriageAppearance), "pvp_private_converted_actor");
        }
        log.Write("pvp_private_converted", new { Connection = context.Id, Character = converted.Id, converted.Revision });
        return CommandResult.Handled;
    }

    async Task<CommandResult> CharacterStatusAsync(GameConnectionContext context, Packet request)
    {
        if (context.Session.Selected is not { } character) return CommandResult.Unhandled;
        if (request.Body.Length == 111)
        {
            if (!context.Session.RecordCharacterStatusSnapshot(request.Body)) return CommandResult.Unhandled;
            await context.Reply(CmdPacketType.CHARACTER_STATUS, [1], "character_status_reported");
            log.Write("character_status_reported", new { Connection = context.Id, Character = character.Id, Bytes = request.Body.Length });
            return CommandResult.Handled;
        }
        if (request.Body.Length != 0) return CommandResult.Unhandled;
        await context.Reply(CmdPacketType.CHARACTER_STATUS, [1], "character_status_ack");
        await context.Notify(NotiPacketType.CHARACTER_STATUS, [], "character_status_request");
        return CommandResult.Handled;
    }

    async Task<CommandResult> GetGrowthCapsuleAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 0) return CommandResult.Unhandled;
        var result = context.Session.ClaimCharacterGrowthCapsule();
        bool Guard() => context.Owner.Execute(() => context.Session.Ready && context.Session.Phase == DfoServer.Game.Session.SessionPhase.Town &&
            context.Owner.Generation == result.Generation && context.Session.SelectionEpoch == result.Epoch &&
            ReferenceEquals(context.Session.Selected, result.Character));
        if (!result.Accepted || result.Character is not { } character)
        {
            await context.Reply(CmdPacketType.GET_GROWTHCAPSULE, [0, (byte)result.Error, (byte)(result.Error >> 8)], "growth_capsule_rejected");
            return CommandResult.Handled;
        }
        await context.Reply(CmdPacketType.GET_GROWTHCAPSULE, [1], "growth_capsule_claimed", Guard);
        if (character.DungeonState is { } state && DfoServer.Game.Characters.CharacterExperienceNotice.ShouldPublish(character.Level))
        {
            var auxiliary = new DfoServer.Game.Characters.CharacterGrowthAuxiliaryState(
                checked((uint)character.Inventory.WinPoints), state.GrowthCapsuleExperience, state.ProficiencyLevel, state.ProficiencyExperience);
            await context.Notify(NotiPacketType.EXP, GrowthPackets.Experience(character.Level, character.Learning, auxiliary,
                DfoServer.Game.Characters.CharacterExperienceDisplay.Ordinary), "growth_capsule_experience", Guard);
        }
        log.Write("growth_capsule_claimed", new { Connection = context.Id, Character = character.Id, character.Revision });
        return CommandResult.Handled;
    }

    Task<CommandResult> StoryDigestAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 0) return Task.FromResult(CommandResult.Unhandled);
        var character = context.Session.AcceptStoryDigest();
        log.Write("story_digest_accepted", new { Connection = context.Id, Character = character?.Id,
            character?.Level, character?.AcceptedStoryLevel, character?.Revision });
        // 匹配客户端在发1446前已更新本地值；这里只保存，下次选角由1382回放。
        return Task.FromResult(CommandResult.Handled);
    }

    async Task<CommandResult> SelectAsync(GameConnectionContext context, Packet request)
    {
        try { return await SelectCoreAsync(context, request); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log.Write("select_failed", new { Connection = context.Id, Reason = error.GetType().Name, error.Message });
            throw;
        }
    }

    async Task<CommandResult> SelectCoreAsync(GameConnectionContext context, Packet request)
    {
        // 原生换频道直接发C2S4；普通选角先请求C2S8，返回选角也有已推送名册。
        bool resumeTown = !context.RosterRequested && !context.SelectionRosterPushed;
        ushort selection=CharacterRequests.Select(request.Body);
        if (context.ChannelSelectionRequired || !context.HasEnteredWorld && !resumeTown &&
            context.Session.ChannelEntry?.Type is 23 or 32 or 45 or 50)
        {
            // 新登录不能沿上次团本端点直接入城；原生主动换频道不先请求名册，仍走原链。
            context.ChannelSelectionRequired = true;
            await context.Reply(CmdPacketType.SELECT_CHARACTER, [0, 96, 0], "raid_relogin_channel_required");
            // 0239D930不读取正文，调用029075C0(5)；0290BB60确认5为MODULE_TYPE_SELECT_CHANNEL。
            await context.Notify(NotiPacketType.REQUEST_MOVING_CHANNEL_SELECTING_SCENE, [], "raid_relogin_channel_select");
            log.Write("raid_relogin_channel_select", new { Connection = context.Id, Channel = context.Channel.Number,
                Type = context.Session.ChannelEntry?.Type, Reason = "fresh-login-requires-channel-selection" });
            return CommandResult.Handled;
        }
        if(context.Session.BeastSelectionBlocked(selection) || context.Session.PvpPrivateSelectionBlocked(selection) || context.Session.RenameCardSelectionBlocked(selection))
        {
            // 023428B1的96明确显示当前频道不允许此操作，失败无额外body且重置选角UI。
            await context.Reply(CmdPacketType.SELECT_CHARACTER,[0,96,0],"pvp_private_channel_rejected");
            return CommandResult.Handled;
        }
        try { context.Session.SelectFromRosterIndex(selection, goldLimits, resumeTown); }
        catch (DfoServer.Game.Creatures.CreatureResourceCapacityException)
        {
            var rejectedEpoch = context.Session.SelectionEpoch;
            log.Write("select_failed", new { Connection = context.Id,
                Reason = DfoServer.Game.Creatures.CreatureResourceSafety.CapacityReason, Channel = context.Channel.Number });
            await context.Reply(CmdPacketType.SELECT_CHARACTER, [0, 96, 0], "creature_resource_recovery_rejected");
            await context.Notify(NotiPacketType.SERVER_NOTICE_MESSAGE,
                ServerNoticePackets.Information(DfoServer.Game.Creatures.CreatureResourceSafety.CapacityMessage),
                "creature_resource_recovery_capacity", () => context.Owner.Execute(() => context.Session.Selected is null &&
                    context.Session.SelectionEpoch == rejectedEpoch));
            return CommandResult.Handled;
        }
        catch (DfoServer.Game.Raids.RaidAdmissionException error)
        {
            log.Write("select_failed", new { Connection = context.Id, Reason = error.Message, Channel = context.Channel.Number });
            // ACK4 023428B1：96 为已证的当前频道拒绝，消费者复位选角界面，不追加业务字段。
            await context.Reply(CmdPacketType.SELECT_CHARACTER, [0, 96, 0], "raid_channel_rejected");
            return CommandResult.Handled;
        }
        bool nativeSwitch = resumeTown;
        resumeTown = context.Session.TownSnapshotResumed;
        // 账号首个角色补给和到期清理先提交，ACK4及首次全量资产只能使用处理后的快照。
        context.Session.AdvanceServerItems(onSelection:true,initializing:true);
        if (expertJobs is not null) context.Session.InitializeExpertJobExperience(expertJobs);
        if (learning is not null)
        {
            var initialization = context.Session.InitializeLearning(learning, expertJobs);
            if (initialization != DfoServer.Game.Skills.SkillLearningFailure.None)
                log.Write("skill_info_unavailable", new { Connection = context.Id, Reason = initialization.ToString() });
        }
        // 1号橱窗是基础预设：槽0缺失或从未选中过橱窗时按当前穿戴落库并记为当前橱窗。
        bool createdBase = avatarPresetService is not null && context.Session.InitializeAvatarPresets(avatarPresetService);
        // 进入场景后不再保留返回选角阶段的重复 C2S8 标记。
        context.SelectionRosterPushed = false;
        int refundedWarSeats = partyDungeons?.RefundEvildomWar(context.Session) ?? 0;
        if (refundedWarSeats > 0)
            log.Write("evildom_war_entry_refunded", new { Connection = context.Id, Character = context.Session.Selected!.Id, Seats = refundedWarSeats });
        var c = context.Session.Selected!;
        var selectedEpoch = context.Session.SelectionEpoch;
        log.Write("selected", new { Connection = context.Id, Character = c.Id, c.Position, c.Return, c.Revision, ResumeTown = resumeTown, NativeSwitch = nativeSwitch,
            UserMode = context.Session.Mode.ToString(), UserState = context.Session.GetState().ToString() });
        if (createdBase)
            log.Write("avatar_preset_base", new { Connection = context.Id, Character = c.Id,
                Capacity = c.Inventory.AvatarPresets.Capacity, Presets = c.Inventory.AvatarPresets.Presets.Length,
                Revision = c.Revision });
        var projectedCharacter = await projection.EnterAsync(context, resumeTown);
        if (expertJobs is not null && context.Session.Selected is { ExpertJobType: >= 1 and <= 4 } selected)
            await context.Notify(NotiPacketType.EXPERT_JOB_INFO, ExpertJobPackets.Info(selected, expertJobs, includeQualifications: true), "expert_job_info");
        context.Session.MarkReady();
        context.HasEnteredWorld = true;
        if (context.Session.CreatureRecoveredOnSelection)
        {
            log.Write("creature_resource_recovered", new { Connection = context.Id, Character = c.Id, Epoch = selectedEpoch });
            await context.Notify(NotiPacketType.SERVER_NOTICE_MESSAGE,
                ServerNoticePackets.Information(DfoServer.Game.Creatures.CreatureResourceSafety.RecoveredMessage),
                "creature_resource_recovered", () => context.Owner.Execute(() => context.Session.Ready &&
                    context.Session.Selected?.Id == c.Id && context.Session.SelectionEpoch == selectedEpoch));
        }
        if (strongway2019 is not null) await strongway2019.RecoverRewardsAsync(context);
        if (warRewards is not null)
        {
            var recovered = context.Session.RecoverEvildomWarRewards(warRewards, warPolicy, recoverHidden: false);
            if (recovered is not null)
            {
                await ClearRewardProjection.PublishAsync(context, recovered,
                    () => context.Session.IsReadyCharacter(recovered.Character.Id));
                log.Write("evildom_war_reward_recovered", new { Connection = context.Id, Character = c.Id, MailIds = recovered.MailIds });
            }
        }
        if (arena is not null)
        {
            var ratingBefore = context.Owner.Execute(() =>
                (Character: context.Session.Selected!, Epoch: context.Session.SelectionEpoch,
                    Grade: context.Session.ReadPvpGrade(context.Session.Selected!)));
            bool complete = arena.RecoverRatings(context.Session);
            await projection.PvpGradeRecoveredAsync(context, ratingBefore.Character, ratingBefore.Epoch, ratingBefore.Grade);
            log.Write("pvp_rating_recovery", new { Connection = context.Id, Character = context.Session.Selected?.Id, Complete = complete });
        }
        if (missionBook is not null)
        {
            var reward = context.Session.RefreshPvpMissions(missionBook);
            pvpMissions?.QueueRewards(context, reward);
            projectedCharacter = projectedCharacter with { Character = context.Session.Selected! };
        }
        pvpMissions?.Queue(context);
        if (totalTeamProjection is not null && totalTeams?.CaptureInitialization(context.Session) is { } totalTeam)
        {
            // 804消费者先取得当前Actor；必须在EnterAsync建立本人实体后回放原名册索引。
            await totalTeamProjection.PublishAsync(context, totalTeam.Team, totalTeam.Selection);
            log.Write("pvp_total_team_initialize", new { Connection = context.Id, Team = totalTeam.Team.Id,
                totalTeam.Team.Revision });
        }
        projectedCharacter = projectedCharacter with { Character = context.Session.Selected! };
        if (tagEvildom is not null && !await tagEvildom.InitializeAsync(context, projectedCharacter)) return CommandResult.Handled;
        if (imperialArena is not null && !await imperialArena.InitializeAsync(context, projectedCharacter)) return CommandResult.Handled;
        projectedCharacter = projectedCharacter with { Character = context.Session.Selected! };
        // 预设容量与列表必须早于窗口打开；与每周配置同属就绪后、任务核对前的固定包序。
        if (avatarPresets is not null) await avatarPresets.DeliverAsync(context);
        await context.Notify(NotiPacketType.NPC_FAVOR_POINT_INFO,
            DfoServer.Network.Builders.Inventory.NpcFavorPackets.Snapshot(projectedCharacter.Character.Inventory.NpcFavor, time?.GetUtcNow()),
            "npc_favor_initialize", () => context.Owner.Execute(() => context.Session.Ready &&
                ReferenceEquals(context.Session.Selected, projectedCharacter.Character)));
        await projection.CashShopRestrictionsAsync(context, projectedCharacter.Character,
            () => context.Owner.Execute(() => context.Session.Ready &&
                ReferenceEquals(context.Session.Selected, projectedCharacter.Character)));
        // 每周地下城固定在入城完成包之后、任务核对与同屏加入之前下发，包序稳定且不依赖其他投影结果。
        if (weekly is not null) await weekly.DeliverAsync(context, includeReset: true);
        social?.Initialize(context);
        await projection.GuildInformationAsync(context, projectedCharacter.Character);
        projection.GuildNpcs?.Post(context);
        await projection.ReconcileQuestsAsync(context);
        projection.Join(context);
        if (guildContribution is not null) await guildContribution.ReadyAsync(context);
        if (partyDungeons is not null && warCatalog is not null)
        {
            await partyDungeons.RecoverEvildomWarAsync(context.Session, warCatalog, context.Stop);
            if (context.Session.ReadEvildomWar() is { } recoveredWar && context.Session.CurrentParty?.Invoke() is { } recoveredParty)
            {
                await PartyDungeonProjection.PublishAsync(recoveredParty.Members.Select(member =>
                    new DfoServer.Game.Dungeons.PartyDungeonNotice(DfoServer.Game.Dungeons.PartyDungeonNoticeKind.EvildomWarStarted,
                        member, recoveredParty.Members, WarView: recoveredWar.Battle.View)));
                log.Write("evildom_war_seat_recovered", new { Connection = context.Id, Character = c.Id,
                    Battle = recoveredWar.Battle.View.BattleId, Revision = recoveredWar.Battle.View.Revision });
            }
        }
        if (raids is not null) await raids.NotifyDisconnAsync(context);
        if (battlePass is not null) await battlePass.ReadyAsync(context);
        return CommandResult.Handled;
    }

    async Task<CommandResult> CheckNameAsync(GameConnectionContext context, Packet request)
    {
        string? name = CharacterRequests.CheckAvailableName(request.Body);
        if (name is null)
        {
            await context.Reply(CmdPacketType.CHECK_DOUBLE_CHARACTER_NAME,
                CharacterPackets.NameCheck(ClientCharacterNameError.InvalidSpecialCharacters), "name_check_invalid");
            return CommandResult.Handled;
        }
        bool exists = context.Session.NameExists(name);
        await context.Reply(CmdPacketType.CHECK_DOUBLE_CHARACTER_NAME, CharacterPackets.NameCheck(exists), "name_check");
        return CommandResult.Handled;
    }

    async Task<CommandResult> CheckPvpPrivateAsync(GameConnectionContext context,Packet request)
    {
        var parsed=CharacterRequests.PvpPrivateCheck(request.Body);
        DfoServer.Game.Characters.NewCharacter? plan=null;
        string reason="unavailable";
        privateCharacters?.TryPrepare("PrivateCheck",parsed.Job,parsed.Grow,DateTimeOffset.UtcNow,out plan,out reason);
        var receipt=context.Session.CheckPvpPrivateCreation(plan);
        log.Write("pvp_private_create_check",new {Connection=context.Id,parsed.Job,parsed.Grow,receipt.Allowed,Reason=reason});
        await context.Reply(CmdPacketType.CHECK_PVP_PRIVATE_CHARACTER,CharacterPackets.PvpPrivateChecked(receipt.Allowed),
            "pvp_private_create_check",()=>context.Session.CanPublishPvpPrivateCreationCheck(receipt));
        return CommandResult.Handled;
    }

    async Task<CommandResult> CreateAsync(GameConnectionContext context, Packet request)
    {
        var parsed = CharacterRequests.ParseCreate(request.Body);
        DfoServer.Game.Characters.CharacterCreationReceipt receipt;
        if(parsed.IsPvpPrivate)
        {
            if(privateCharacters is null || !privateCharacters.TryPrepare(parsed.Name,parsed.Job,parsed.PvpGrow,DateTimeOffset.UtcNow,out var plan,out _) ||
                context.Session.CreatePvpPrivateCharacterForClient(plan!) is not {} committed)
            {
                // 023433F2失败仅消费统一error u16；19结束本次创建，不伪造任何角色或资格提示。
                await context.Reply(CmdPacketType.CREATE_CHARACTER,[0,19,0],"pvp_private_create_rejected");
                return CommandResult.Handled;
            }
            receipt=committed;
        }
        else receipt = context.Session.CreateCharacterForClient(parsed.Name, characters.Get(parsed.Job), learning, tutorials?.Get(parsed.Job));
        bool CanSend() => context.Session.CanPublishCreation(receipt);
        await context.Reply(CmdPacketType.CREATE_CHARACTER, CharacterPackets.Created(receipt.Created), "create_committed", CanSend);
        await context.Notify(NotiPacketType.USERINFO, CharacterPackets.Roster(receipt.Roster.Entries.ToArray(), receipt.Roster.Capacity, renameItems), "created_roster", CanSend);
        context.Session.MarkRosterPublished(receipt.Roster);
        return CommandResult.Handled;
    }

    async Task<CommandResult> DeleteAsync(GameConnectionContext context, Packet request)
    {
        var parsed = CharacterRequests.Delete(request.Body);
        var original = context.Owner.Execute(() => (context.Session.Selected, context.Session.SelectionEpoch, context.Session.Phase));
        var result = context.Session.DeleteCharacterFromRoster(parsed.RosterIndex, parsed.ConfirmationName);
        log.Write(result.Accepted ? "character_deleted" : "character_delete_rejected", new
        {
            Connection = context.Id, RosterIndex = parsed.RosterIndex, result.Reason,
            Character = result.Receipt?.Deleted.Id, Slot = result.Receipt?.Deleted.Slot,
            Revision = result.Receipt?.Deleted.Revision, result.SelectionEpoch
        });
        bool CanSend() => result.Receipt is { } committed ? context.Session.CanPublishDeletion(committed) : context.Owner.Execute(() =>
            context.Session.SelectionEpoch == original.SelectionEpoch && context.Session.Phase == original.Phase &&
            ReferenceEquals(context.Session.Selected, original.Selected));
        await context.Reply(CmdPacketType.DELETE_CHARACTER, CharacterPackets.Deleted(result),
            result.Accepted ? "character_delete_committed" : "character_delete_rejected", CanSend);
        if (result.Receipt is { } receipt)
        {
            await context.Notify(NotiPacketType.USERINFO, CharacterPackets.Roster(receipt.Roster.Entries.ToArray(), receipt.Roster.Capacity, renameItems), "deleted_roster", CanSend);
            context.Session.MarkRosterPublished(receipt.Roster);
            // ACK6的消费者随后发空C2S645；新名册已主动下发，后续显式C2S8可以正常刷新。
            context.RosterRequested = true;
            context.SelectionRosterPushed = false;
        }
        return CommandResult.Handled;
    }

    async Task<CommandResult> ChangeSlotAsync(GameConnectionContext context, Packet request)
    {
        var parsed = CharacterRequests.ChangeSlot(request.Body);
        var result = context.Session.ChangeCharacterSlots(parsed.IndexA, parsed.IndexB);
        log.Write(result.Accepted ? "character_slot_change" : "character_slot_change_rejected", new
        {
            Connection = context.Id, IndexA = parsed.IndexA, IndexB = parsed.IndexB, result.Reason, result.SelectionEpoch,
            Count = result.Receipt?.Roster.Entries.Length
        });
        if (result.Receipt is not { } receipt) return CommandResult.Handled;
        bool CanSend() => context.Session.CanPublishSlotChange(receipt);
        if (result.Reason == "committed")
        {
            // 客户端拖动后本地行序已与本次互换一致：先安装新行序，再只回ACK。
            // 不再整份回推名册，避免客户端清空并重建名册列表把滚动条复位到第一行。
            context.Session.MarkRosterPublished(receipt.Roster);
            await context.Reply(CmdPacketType.CHANGE_CHARAC_SLOT, CharacterPackets.SlotChanged(), "character_slot_ack", CanSend);
            return CommandResult.Handled;
        }
        // 同索引/名册不匹配没有写库，仍用当前名册覆盖客户端本地拖动结果，使其退出拖动状态。
        await context.Reply(CmdPacketType.CHANGE_CHARAC_SLOT, CharacterPackets.SlotChanged(), "character_slot_ack", CanSend);
        await context.Notify(NotiPacketType.USERINFO, CharacterPackets.Roster(receipt.Roster.Entries.ToArray(), receipt.Roster.Capacity, renameItems),
            "character_slot_roster", CanSend);
        context.Session.MarkRosterPublished(receipt.Roster);
        return CommandResult.Handled;
    }

    async Task<CommandResult> HiddenRosterAsync(GameConnectionContext context, Packet request)
    {
        CharacterRequests.HiddenRoster(request.Body);
        if (!context.Session.CheckState(DfoServer.Game.Session.UserState.CharacterSelect)) return CommandResult.Unhandled;
        long epoch = context.Session.SelectionEpoch;
        bool Guard() => context.Session.SelectionEpoch == epoch && context.Session.CheckState(DfoServer.Game.Session.UserState.CharacterSelect);
        await context.Reply(CmdPacketType.CHARAC_VIEW_HIDDEN_CHARAC_INFO, CharacterPackets.HiddenRoster(), "hidden_character_roster", Guard);
        if (adventure is not null && Guard()) await adventure.InformationAsync(context);
        if (selectionContents is not null && Guard()) await selectionContents.TowersAsync(context);
        return CommandResult.Handled;
    }

    async Task<CommandResult> ContentsAsync(GameConnectionContext context, Packet request)
    {
        byte index = CharacterRequests.Contents(request.Body);
        if (selectionContents is null) return CommandResult.Unhandled;
        await selectionContents.CharacterAsync(context, index);
        return CommandResult.Handled;
    }

    async Task<CommandResult> RosterAsync(GameConnectionContext context, Packet request)
    {
        if (!CharacterRequests.IsRoster(request.Body))
            return await OtherPlayerAsync(context, request);
        if (context.SelectionRosterPushed)
        {
            // 返回选角已主动发送名册；客户端仍会按原流程补发一次 C2S8，此帧只确认请求已消费。
            context.SelectionRosterPushed = false;
            context.RosterRequested = true;
            return CommandResult.Handled;
        }
        if (context.RosterRequested)
        {
            var roster = context.Session.PrepareRoster();
            await context.Notify(NotiPacketType.USERINFO, CharacterPackets.Roster(roster.Entries.ToArray(), roster.Capacity, renameItems), "requested_roster",
                () => context.Session.CanPublishRoster(roster));
            context.Session.MarkRosterPublished(roster);
        }
        context.RosterRequested = true;
        return CommandResult.Handled;
    }
}
