using System.Globalization;
using dc.en;
using dc.en.inter;
using dc.tool;

public readonly record struct WorldItemClaimEvent(string Kind, string Room, int Seed, int X, int Y, string ItemId);

namespace DeadCellsMultiplayerMod
{
public partial class ModEntry
{
    private const string WorldItemKindDrop = "DROP";
    private const string WorldItemKindAltar = "ALTAR";
    private const string WorldItemKindLegend = "LEGEND";
    private const string WorldItemKindShop = "SHOP";

    private sealed class PendingWorldItemCheck
    {
        public required string Kind;
        public required dc.Entity Entity;
        public required string Room;
        public required int Seed;
        public required int X;
        public required int Y;
        public required string ItemId;
        public required nint OriginalItemPtr;
        public required long ExpiresAt;
    }

    private readonly List<PendingWorldItemCheck> _pendingWorldItemChecks = new();
    private readonly List<WorldItemClaimEvent> _claimedWorldItems = new();
    private readonly HashSet<string> _claimedWorldItemKeys = new(StringComparer.Ordinal);
    private bool _applyingRemoteWorldItemClaim;
    private bool _worldItemSyncRegistered;

    private static bool IsSyncableEquipmentItem(InventItem? item)
    {
        // Only sync equipment (weapons, shields, bows, skills/actives, amulets).
        // Scrolls (UpgradeShrine) and non-equipment drops (cells, gems, food, blueprints, keys)
        // are intentionally NOT synced so each player can still pick up scrolls independently.
        return item?.kind is InventItemKind.Weapon or InventItemKind.Active or InventItemKind.Talisman;
    }

    private static string SafeEquipmentItemId(InventItem? item)
    {
        try
        {
            var raw = item?.getItemKind()?.ToString() ?? string.Empty;
            return raw.Replace("|", "/", StringComparison.Ordinal)
                      .Replace("\r", string.Empty, StringComparison.Ordinal)
                      .Replace("\n", string.Empty, StringComparison.Ordinal);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string MakeWorldItemClaimKey(WorldItemClaimEvent ev) =>
        string.Create(CultureInfo.InvariantCulture, $"{ev.Kind}|{ev.Room}|{ev.Seed}|{ev.X}|{ev.Y}|{ev.ItemId}");

    private void ClearWorldItemSync(bool changingRoom)
    {
        _pendingWorldItemChecks.Clear();
        if (!changingRoom)
        {
            _claimedWorldItems.Clear();
            _claimedWorldItemKeys.Clear();
        }
    }

    private void RegisterWorldItemSync()
    {
        if (_worldItemSyncRegistered)
            return;
        _worldItemSyncRegistered = true;

        Hook_ItemDrop.onActivate += (orig, drop, hero, lp) =>
        {
            PendingWorldItemCheck? check = null;
            if (!_applyingRemoteWorldItemClaim &&
                drop != null &&
                !_byEntity.ContainsKey(drop.HashlinkPointer) &&
                hero != null &&
                hero.HashlinkPointer == me?.HashlinkPointer &&
                IsSyncableEquipmentItem(drop.item))
            {
                check = CreatePendingWorldItemCheck(WorldItemKindDrop, drop, drop.item);
            }

            orig(drop, hero, lp);

            if (check != null && !TryEmitWorldItemClaimIfConsumed(check))
                _pendingWorldItemChecks.Add(check);
        };

        Hook_ItemAltar.onActivate += (orig, altar, hero, lp) =>
        {
            PendingWorldItemCheck? check = null;
            if (!_applyingRemoteWorldItemClaim &&
                altar != null &&
                hero != null &&
                hero.HashlinkPointer == me?.HashlinkPointer &&
                IsSyncableEquipmentItem(altar.item))
            {
                check = CreatePendingWorldItemCheck(WorldItemKindAltar, altar, altar.item);
            }

            orig(altar, hero, lp);

            if (check != null && !TryEmitWorldItemClaimIfConsumed(check))
                _pendingWorldItemChecks.Add(check);
        };

        Hook_LegendaryAltar.onActivate += (orig, altar, hero, lp) =>
        {
            PendingWorldItemCheck? check = null;
            if (!_applyingRemoteWorldItemClaim &&
                altar != null &&
                hero != null &&
                hero.HashlinkPointer == me?.HashlinkPointer &&
                IsSyncableEquipmentItem(altar.item))
            {
                check = CreatePendingWorldItemCheck(WorldItemKindLegend, altar, altar.item);
            }

            orig(altar, hero, lp);

            if (check != null && !TryEmitWorldItemClaimIfConsumed(check))
                _pendingWorldItemChecks.Add(check);
        };

        Hook_ShopBooth.onActivate += (orig, booth, hero, lp) =>
        {
            PendingWorldItemCheck? check = null;
            if (!_applyingRemoteWorldItemClaim &&
                booth != null &&
                hero != null &&
                hero.HashlinkPointer == me?.HashlinkPointer &&
                IsSyncableEquipmentItem(booth.item))
            {
                check = CreatePendingWorldItemCheck(WorldItemKindShop, booth, booth.item);
            }

            orig(booth, hero, lp);

            if (check != null && !TryEmitWorldItemClaimIfConsumed(check))
                _pendingWorldItemChecks.Add(check);
        };

        Hook_Hero.onAfterPickItem += (orig, hero, item) =>
        {
            orig(hero, item);
            if (_pendingWorldItemChecks.Count > 0 && hero?.HashlinkPointer == me?.HashlinkPointer)
                FlushPendingWorldItemChecks(Environment.TickCount64);
        };
    }

    private PendingWorldItemCheck? CreatePendingWorldItemCheck(string kind, dc.Entity entity, InventItem? item)
    {
        if (item == null || _teamNet is not { IsAlive: true, HasRemote: true })
            return null;
        if (entity._level?.map is not { } map || !TryGetLocalLevelContext(out var level, out var branch))
            return null;

        return new PendingWorldItemCheck
        {
            Kind = kind,
            Entity = entity,
            Room = PortableCore.InteractionState.ContextKey(level, branch),
            Seed = map.seed,
            X = entity.cx,
            Y = entity.cy,
            ItemId = SafeEquipmentItemId(item),
            OriginalItemPtr = item.HashlinkPointer,
            ExpiresAt = Environment.TickCount64 + 15000
        };
    }

    private bool IsPendingWorldItemConsumed(PendingWorldItemCheck check)
    {
        try
        {
            if (check.Entity.destroyed || check.Entity.life <= 0)
                return true;

            InventItem? currentItem = check.Entity switch
            {
                ItemDrop d => d.item,
                ItemAltar a => a.item,
                LegendaryAltar l => l.item,
                ShopBooth s => s.item,
                _ => null
            };

            return currentItem == null || currentItem.HashlinkPointer != check.OriginalItemPtr;
        }
        catch
        {
            return true;
        }
    }

    private bool TryEmitWorldItemClaimIfConsumed(PendingWorldItemCheck check)
    {
        if (!IsPendingWorldItemConsumed(check))
            return false;

        var ev = new WorldItemClaimEvent(check.Kind, check.Room, check.Seed, check.X, check.Y, check.ItemId);
        var key = MakeWorldItemClaimKey(ev);
        if (_claimedWorldItemKeys.Add(key))
        {
            _claimedWorldItems.Add(ev);
            if (_teamNet is { IsAlive: true } net)
            {
                net.SendWorldItemClaim(ev.Kind, ev.Room, ev.Seed, ev.X, ev.Y, ev.ItemId);
                Logger.Information("[NetMod][WorldItemSync] Broadcasted {Kind} pickup item={Item} room={Room} at ({X},{Y})",
                    ev.Kind, ev.ItemId, ev.Room, ev.X, ev.Y);
            }
        }
        return true;
    }

    private void FlushPendingWorldItemChecks(long now)
    {
        for (int i = _pendingWorldItemChecks.Count - 1; i >= 0; i--)
        {
            var check = _pendingWorldItemChecks[i];
            if (TryEmitWorldItemClaimIfConsumed(check) || now >= check.ExpiresAt)
                _pendingWorldItemChecks.RemoveAt(i);
        }
    }

    private void TickWorldItemSync(Hero hero, NetNode net)
    {
        var now = Environment.TickCount64;
        if (_pendingWorldItemChecks.Count > 0)
            FlushPendingWorldItemChecks(now);

        if (net.TryConsumeWorldItemClaims(out var incoming))
        {
            try
            {
                foreach (var ev in incoming)
                {
                    var key = MakeWorldItemClaimKey(ev);
                    if (_claimedWorldItemKeys.Add(key))
                        _claimedWorldItems.Add(ev);
                    TryApplyRemoteWorldItemClaim(hero, ev);
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(incoming);
            }
        }

        // Also reconcile previously claimed items when entering a room/sublevel later.
        if (_claimedWorldItems.Count > 0 && hero._level?.map is { } map &&
            TryGetLocalLevelContext(out var level, out var branch))
        {
            var room = PortableCore.InteractionState.ContextKey(level, branch);
            for (int i = 0; i < _claimedWorldItems.Count; i++)
            {
                var ev = _claimedWorldItems[i];
                if (ev.Seed == map.seed && string.Equals(ev.Room, room, StringComparison.Ordinal))
                    TryApplyRemoteWorldItemClaim(hero, ev);
            }
        }
    }

    private void TryApplyRemoteWorldItemClaim(Hero hero, WorldItemClaimEvent ev)
    {
        var level = hero._level;
        if (level?.entities == null || level.map == null)
            return;
        if (level.map.seed != ev.Seed)
            return;
        if (!TryGetLocalLevelContext(out var levelId, out var branch))
            return;
        if (!string.Equals(PortableCore.InteractionState.ContextKey(levelId, branch), ev.Room, StringComparison.Ordinal))
            return;

        _applyingRemoteWorldItemClaim = true;
        try
        {
            dc.Entity? bestExact = null;
            double bestExactDistSq = double.MaxValue;
            dc.Entity? bestAny = null;
            double bestAnyDistSq = double.MaxValue;

            double maxExactRadiusSq = ev.Kind == WorldItemKindDrop ? 36.0 : 16.0; // 6 cells for ground drops, 4 for altars/shops
            double maxAnyRadiusSq = ev.Kind == WorldItemKindDrop ? 9.0 : 9.0;     // 3 cells fallback

            var entities = level.entities;
            for (int i = 0; i < entities.length; i++)
            {
                var raw = entities.getDyn(i);
                if (raw is not dc.Entity ent || ent.destroyed)
                    continue;

                InventItem? candidateItem = null;
                switch (ev.Kind)
                {
                    case WorldItemKindDrop when ent is ItemDrop drop && !_byEntity.ContainsKey(drop.HashlinkPointer):
                        candidateItem = drop.item;
                        break;
                    case WorldItemKindAltar when ent is ItemAltar altar:
                        candidateItem = altar.item;
                        break;
                    case WorldItemKindLegend when ent is LegendaryAltar legend:
                        candidateItem = legend.item;
                        break;
                    case WorldItemKindShop when ent is ShopBooth shop:
                        candidateItem = shop.item;
                        break;
                    default:
                        continue;
                }

                if (!IsSyncableEquipmentItem(candidateItem))
                    continue;

                double dx = ent.cx - ev.X;
                double dy = ent.cy - ev.Y;
                double distSq = dx * dx + dy * dy;

                var candidateId = SafeEquipmentItemId(candidateItem);
                if (!string.IsNullOrEmpty(ev.ItemId) &&
                    string.Equals(candidateId, ev.ItemId, StringComparison.Ordinal) &&
                    distSq <= maxExactRadiusSq && distSq < bestExactDistSq)
                {
                    bestExact = ent;
                    bestExactDistSq = distSq;
                }
                else if (distSq <= maxAnyRadiusSq && distSq < bestAnyDistSq)
                {
                    bestAny = ent;
                    bestAnyDistSq = distSq;
                }
            }

            var target = bestExact ?? bestAny;
            if (target == null)
                return;

            target.destroy();

            Logger.Information("[NetMod][WorldItemSync] Removed remotely claimed {Kind} item={Item} at ({X},{Y})",
                ev.Kind, ev.ItemId, ev.X, ev.Y);
        }
        catch (Exception ex)
        {
            Logger.Warning("[NetMod][WorldItemSync] Failed to remove remote {Kind} item={Item}: {Message}",
                ev.Kind, ev.ItemId, ex.Message);
        }
        finally
        {
            _applyingRemoteWorldItemClaim = false;
        }
    }
}
}
