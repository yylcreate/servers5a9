using DfoServer.Game.Accounts;
using DfoServer.Game.Raids;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Dungeons;

internal sealed partial class PartyDungeonService
{
    internal HashSet<ushort>? RetireFiendwarTakeover(GameSession leader, AntonRaidBattle.FiendwarTakeover transfer)
    {
        var party = parties.Current(leader);
        if (party is null || !parties.IsCurrent(party) ||
            !party.Members.Any(member => member.Slot == party.Leader && ReferenceEquals(member.Actor.Session, leader)) ||
            !party.Members.Select(member => member.Actor.Session).ToHashSet()
                .SetEquals(transfer.Pending.Members.Select(row => row.Actor.Session))) return null;
        HashSet<ushort>? Retire()
        {
            if (!parties.IsCurrent(party) || party.Members.Any(row => !row.Actor.Session.CanRetireFiendwarTakeover(transfer))) return null;
            var excluded = party.Members.SelectMany(row => row.Actor.Session.CaptureFiendwarPreviousKeys(transfer)).ToHashSet();
            foreach (var row in party.Members) row.Actor.Session.RetireFiendwarTakeover(transfer, excluded);
            if (!transfer.Pending.Battle.RetireFiendwarTakeover(transfer))
                throw new InvalidOperationException("全员退休后原接管凭证不得失效");
            return excluded;
        }
        if (leader.PartyDungeon is { } previous)
            return previous.Execute(_ => Retire());
        return AccountOwners.Lease.ExecuteGroup(party.Members.Select(row => (row.Actor.Owner, row.Actor.Character.Id)).ToArray(), Retire);
    }

    internal FiendwarEntryPreparation? PrepareFiendwarTakeover(GameSession leader, AntonRaidBattle.FiendwarTakeover transfer,
        DungeonRoomCatalog rooms, HashSet<ushort> excluded)
    {
        var party = parties.Current(leader);
        if (party is null || !parties.IsCurrent(party) || !transfer.Current ||
            transfer.Stage != AntonRaidBattle.FiendwarTakeoverStage.Retired) return null;
        transfer.Stage = AntonRaidBattle.FiendwarTakeoverStage.Preparing;
        var instance = new PartyDungeonInstance(Guid.NewGuid(), party, store);
        var prepared = new List<(PartyMember Member, GameSession.PartyDungeonPreparation Preparation)>();
        FiendwarEntryPreparation? pending = null;
        try
        {
            foreach (var member in party.Members.OrderBy(row => row.Slot == party.Leader ? -1 : row.Slot))
            {
                var token = member.Actor.Session.PrepareFiendwarTakeover(transfer, rooms, instance.Id, prepared.FirstOrDefault().Preparation);
                if (token is null) return null;
                prepared.Add((member, token));
            }
            pending = new(party, leader, instance, checked((uint)transfer.Target.Dungeon), 2, [], prepared, transfer, excluded);
            bool held = AccountOwners.Lease.ExecuteGroup(party.Members.Select(row => (row.Actor.Owner, row.Actor.Character.Id)).ToArray(), () =>
            {
                if (!parties.IsCurrent(party) || !transfer.Current || prepared.Any(row => !row.Member.Actor.Session.CanHoldFiendwarKeys(row.Preparation))) return false;
                foreach (var row in prepared) row.Member.Actor.Session.HoldFiendwarKeys(pending, row.Preparation);
                return true;
            });
            if (!held) { pending.Dispose(); pending = null; }
            return pending;
        }
        finally { if (pending is null) foreach (var row in prepared) row.Member.Actor.Session.DiscardPartyPreparation(row.Preparation); }
    }
}
