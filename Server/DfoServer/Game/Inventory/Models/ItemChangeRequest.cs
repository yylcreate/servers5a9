namespace DfoServer.Game.Inventory.Models;

internal readonly record struct ItemChangeRequest(InventorySlot Source, InventorySlot Target, int TargetItemId)
{
    public static bool SupportsList(InventoryListType list) =>
        list is InventoryListType.Main or InventoryListType.Avatar or InventoryListType.Pet;
}
