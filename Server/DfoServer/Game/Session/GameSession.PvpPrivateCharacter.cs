using DfoServer.Game.Characters;

namespace DfoServer.Game.Session;

internal sealed record PvpPrivateCreationCheck(byte Job,byte Grow,long Generation,long SelectionEpoch,bool Allowed);

internal sealed partial class GameSession
{
    PvpPrivateCreationCheck? pendingPvpPrivateCreation;

    public PvpPrivateCreationCheck CheckPvpPrivateCreation(NewCharacter? prepared)=>owner.Execute(()=>
    {
        bool allowed=Selected is null && Phase==SessionPhase.Unselected && prepared?.PvpPrivateCreation is {} creation &&
            repository.CanCreatePvpPrivate(owner,prepared.Job,(byte)(prepared.GrowType&15),creation);
        var result=new PvpPrivateCreationCheck(prepared?.Job??0,prepared?.GrowType??0,owner.Generation,SelectionEpoch,allowed);
        pendingPvpPrivateCreation=allowed ? result : null;
        return result;
    });

    public bool CanPublishPvpPrivateCreationCheck(PvpPrivateCreationCheck receipt)=>owner.Execute(()=>
        Selected is null && Phase==SessionPhase.Unselected && receipt.Generation==owner.Generation && receipt.SelectionEpoch==SelectionEpoch &&
        (!receipt.Allowed || ReferenceEquals(pendingPvpPrivateCreation,receipt)));

    public CharacterCreationReceipt? CreatePvpPrivateCharacterForClient(NewCharacter prepared)=>owner.Execute(()=>
    {
        if(prepared.PvpPrivateCreation is null || Selected is not null || Phase!=SessionPhase.Unselected ||
            pendingPvpPrivateCreation is not {Allowed:true} choice || choice.Generation!=owner.Generation ||
            choice.SelectionEpoch!=SelectionEpoch || choice.Job!=prepared.Job || choice.Grow!=prepared.GrowType) return null;
        // 初次资格只负责打开命名界面；最终事务再次核验等级、唯一分支和冷却，失败不半建角色。
        if(!repository.CanCreatePvpPrivate(owner,prepared.Job,prepared.GrowType,prepared.PvpPrivateCreation)) return null;
        var created=repository.Create(owner,prepared);
        pendingPvpPrivateCreation=null;SelectionEpoch++;
        return new CharacterCreationReceipt(created,CaptureRoster());
    });

    public (Character? Converted, DfoServer.Game.Inventory.Models.InventoryResult? StripResult) ConvertSelectedPvpPrivateToNormal(
        DfoServer.GameWorld.Items.ItemCatalog? items = null) => owner.Execute(() =>
    {
        if (!Ready || Phase != SessionPhase.Town || HasPendingInventoryCommit || Selected is not { IsPvpPrivate: true } current)
            return default;
        var stripPlan = items is null ? null : DfoServer.Game.Pvp.PvpPrivateCharacterService.StripPvpFreeEquipmentPlan(current, items);
        var converted = repository.ConvertPvpPrivateToNormal(owner, current, stripPlan,
            (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds());
        Selected = converted;
        DfoServer.Game.Inventory.Models.InventoryResult? stripResult = stripPlan is { Changed: true }
            ? new(true, 0, stripPlan) { Receipt = InventoryReceipt(current) }
            : null;
        return (converted, stripResult);
    });
}
