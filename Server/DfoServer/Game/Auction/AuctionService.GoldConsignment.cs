using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Auction;

internal sealed partial class AuctionService
{
    const string GoldSender = "金币寄售";

    int GoldChunkLimit(Character character) => Math.Max(1,
        new CurrencyService(goldLimits ?? throw new InvalidOperationException("金币寄售未装配携带上限目录")).CarryLimit(character));

    // 仅用于列表投影，绝不把该核心铸造成背包实例或普通物品邮件。
    AuctionRegisterDecision PlanRegisterGold(Character character, AuctionRegisterRequest request, long now)
    {
        if (request.SourceList != 0 || request.SourceSlot != 0 || request.BuyoutEcho != 0 ||
            request.StartingPrice != -1 || request.ItemCount <= 0 || request.BuyoutPrice <= 0 ||
            !AuctionGoldTickets.TryGetByItemId(request.ItemTemplateId, out var ticket))
            return AuctionRegisterDecision.Reject(AuctionRegisterError.InvalidRequest);
        long principal = (long)ticket.FaceGold * request.ItemCount;
        long totalPrice = (long)request.BuyoutPrice * request.ItemCount;
        if (principal > int.MaxValue || totalPrice > int.MaxValue || request.BuyoutPrice > character.Inventory.AuctionGoldLimit)
            return AuctionRegisterDecision.Reject(AuctionRegisterError.PriceOutOfRange);
        if (principal + ListingDepositGold > character.Inventory.Gold)
            return AuctionRegisterDecision.Reject(AuctionRegisterError.InsufficientGold);
        if (store.CountSellerListings(character.Id, now) >= SellerListingCap)
            return AuctionRegisterDecision.Reject(AuctionRegisterError.ListingLimit);
        var duration = AuctionDurationResolution.Resolve(request.DurationHours);
        var before = character.Inventory;
        var after = before with { Gold = checked((uint)(before.Gold - principal - ListingDepositGold)) };
        var core = new ItemCore(ticket.ItemId, ItemKind.Material, request.ItemCount);
        return AuctionRegisterDecision.Ok(new(new(InventoryListType.Main, 0), 0, 0,
            ticket.ItemId, (byte)ItemKind.Material, request.ItemCount, itemEntrySnapshot(core), request.BuyoutPrice,
            request.BuyoutPrice, duration.Applied, now, checked(now + (long)duration.Applied * 3600),
            new(before, after, "auction_gold_register", new(character)), null)
        {
            DepositGold = ListingDepositGold,
            CustodySource = AuctionCustodySource.GoldBalance,
            PriceCurrency = AuctionPriceCurrency.Cera
        });
    }

    internal static bool TryGoldPrincipal(AuctionListing listing, out long principal)
    {
        principal = 0;
        if (!listing.IsGoldConsignment || listing.ItemCount <= 0 ||
            !AuctionGoldTickets.TryGetByItemId(listing.ItemTemplateId, out var ticket)) return false;
        principal = (long)ticket.FaceGold * listing.ItemCount;
        return principal is > 0 and <= int.MaxValue;
    }

    AuctionCustodyMail GoldPrincipalMail(string key, Character recipient, long amount, long now, string? text = null) =>
        new(key, recipient.Id, true, GoldSender, text ?? "金币寄售本金及实收押金退回，按携带上限分封领取。", 0, [], now, null)
        { PrincipalGold = amount, PrincipalChunkLimit = GoldChunkLimit(recipient) };

    AuctionCancelDecision PlanCancelGold(Character character, AuctionListing listing, long now)
    {
        if (!TryGoldPrincipal(listing, out long principal) || listing.DepositGold < 0)
            return AuctionCancelDecision.Reject(AuctionCancelError.Unavailable);
        return AuctionCancelDecision.Ok(new(listing.ListingId, listing.ItemTemplateId, listing.ItemKind,
            listing.ItemCount, listing.ItemCount, listing.ExpiresAtUnix,
            new(character.Inventory, character.Inventory, "auction_gold_cancel", new(character)),
            listing.ItemEntry.ToImmutableArray(), GoldPrincipalMail($"auction:cancel:{listing.ListingId}", character,
                principal + listing.DepositGold, now))
        { CustodySource = listing.CustodySource, PriceCurrency = listing.PriceCurrency, SourceDepositGold = listing.DepositGold });
    }

    public AuctionBuyDecision PlanBuyGold(Character buyer, AuctionListing? listing, AuctionGoldBuyRequest request, long now)
    {
        if (request.ListingId <= 0 || request.Amount <= 0)
            return AuctionBuyDecision.Reject(AuctionBuyError.InvalidRequest);
        if (listing is null) return AuctionBuyDecision.Reject(AuctionBuyError.NotFound);
        if (listing.State != AuctionListingState.Active) return AuctionBuyDecision.Reject(AuctionBuyError.NotActive);
        if (listing.ExpiresAtUnix <= now) return AuctionBuyDecision.Reject(AuctionBuyError.Expired);
        if (listing.SellerCharacterId == buyer.Id) return AuctionBuyDecision.Reject(AuctionBuyError.SelfBuy);
        if (!TryGoldPrincipal(listing, out long principal) || listing.DepositGold < 0 || listing.SellerCharacterId is null)
            return AuctionBuyDecision.Reject(AuctionBuyError.Unavailable);
        if (request.ExtraRaw is { } extra && extra != (uint)listing.ItemTemplateId)
            return AuctionBuyDecision.Reject(AuctionBuyError.TemplateMismatch);
        if (request.ExpiresAtUnix != listing.ExpiresAtUnix)
            return AuctionBuyDecision.Reject(AuctionBuyError.StalePlan);
        long price = (long)listing.BuyoutPrice * listing.ItemCount;
        if (price is <= 0 or > int.MaxValue) return AuctionBuyDecision.Reject(AuctionBuyError.Unavailable);
        if (request.Amount != price) return AuctionBuyDecision.Reject(AuctionBuyError.AmountMismatch);
        var before = buyer.Inventory;
        if (CurrencyWallet.Get(before, CurrencyKind.Cera) < price)
            return AuctionBuyDecision.Reject(AuctionBuyError.InsufficientGold, "Cera余额不足");
        var after = CurrencyWallet.Set(before, CurrencyKind.Cera, CurrencyWallet.Get(before, CurrencyKind.Cera) - price);
        bool coupon = store.AuctionCouponActive(listing.SellerCharacterId.Value, now);
        long proceeds = SellerProceeds(price, TaxPercent(coupon, true));
        var sellerItems = proceeds > 0
            ? ImmutableArray.Create(new InventoryItem(0, new(InventoryListType.Main, 0),
                new ItemCore(2681762, ItemKind.Material, checked((int)proceeds))))
            : ImmutableArray<InventoryItem>.Empty;
        var custody = ImmutableArray.Create(
            GoldPrincipalMail(CustodyItemKey(listing.ListingId), buyer, principal, now),
            new AuctionCustodyMail(CustodyGoldKey(listing.ListingId), listing.SellerCharacterId.Value, false, GoldSender,
                $"寄售成交，实收代币券 {proceeds}，退还实收押金 {listing.DepositGold} 金币。",
                checked((uint)listing.DepositGold), sellerItems, now, null));
        return AuctionBuyDecision.Ok(new(listing.ListingId, listing.ItemTemplateId, listing.ItemKind, listing.ItemCount,
            listing.SellerCharacterId, listing.SellerName, listing.BuyoutPrice, price, proceeds,
            listing.ItemCount == 1 ? AuctionBuyAmountBasis.UnitEqualsTotal : AuctionBuyAmountBasis.TotalPrice,
            request.Amount, request.ExpiresAtUnix, true, custody,
            new(before, after, "auction_gold_buy", new(buyer)), now, listing.ExpiresAtUnix)
        { SourceItemEntry = listing.ItemEntry.ToImmutableArray(), SourceDepositGold = listing.DepositGold,
            CustodySource = listing.CustodySource, PriceCurrency = listing.PriceCurrency });
    }
}

/// <summary>金市185独立正文：13B两DWORD，或17B附带原样模板回显，不拼造成普通30B。</summary>
internal sealed record AuctionGoldBuyRequest(int Amount, int ListingId, uint ExpiresAtUnix, uint? ExtraRaw)
{
    public static AuctionGoldBuyRequest Parse(ReadOnlySpan<byte> body)
    {
        if (body.Length is not (13 or 17) || body[0] != 1)
            throw new InvalidDataException("金市185必须为mode1的13或17字节正文");
        return new(BitConverter.ToInt32(body[1..5]), BitConverter.ToInt32(body[5..9]),
            BitConverter.ToUInt32(body[9..13]), body.Length == 17 ? BitConverter.ToUInt32(body[13..17]) : null);
    }
}
