using System.Globalization;
using dc.en;
using dc.en.inter;
using dc.tool;
using ModCore.Utilities;

public readonly record struct WorldItemClaimEvent(string Kind, string Room, int Seed, int X, int Y, string ItemId);

namespace DeadCellsMultiplayerMod
{
public partial class ModEntry
{
    private const string WorldItemKindDrop = "DROP";
    private const string WorldItemKindAltar = "ALTAR";
    private const string WorldItemKindLegend = "LEGEND";
    private const string WorldItemKindShop = "SHOP";
    private const string WorldItemKindKeyGain = "KEY_GAIN";
    private const string WorldItemKindKeySpend = "KEY_SPEND";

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
    private readonly HashSet<string> _appliedClaimsInCurrentRoom = new(StringComparer.Ordinal);
    private readonly List<(WorldItemClaimEvent Ev, long ExpiresAt)> _unappliedRoomClaims = new();
    private long _nextUnappliedClaimRetryAt;
    private string _lastWorldItemReconcileRoom = string.Empty;
    private int _lastWorldItemReconcileSeed;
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
        _appliedClaimsInCurrentRoom.Clear();
        _unappliedRoomClaims.Clear();
        _nextUnappliedClaimRetryAt = 0;
        _lastWorldItemReconcileRoom = string.Empty;
        _lastWorldItemReconcileSeed = 0;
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

        Hook_Hero.pickItem += (orig, hero, from, item, done) =>
        {
            orig(hero, from, item, done);
            if (!_applyingRemoteWorldItemClaim &&
                hero != null &&
                hero.HashlinkPointer == me?.HashlinkPointer &&
                item?.kind is InventItemKind.BagItem bag)
            {
                var keyId = bag.Param0?.ToString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(keyId) &&
                    _teamNet is { IsAlive: true, HasRemote: true } net &&
                    hero._level?.map is { } map &&
                    TryGetLocalLevelContext(out var levelId, out var branch))
                {
                    var room = PortableCore.InteractionState.ContextKey(levelId, branch);
                    var at = (dc.Entity?)from ?? hero;
                    var ev = new WorldItemClaimEvent(WorldItemKindKeyGain, room, map.seed, at.cx, at.cy, keyId);
                    var key = MakeWorldItemClaimKey(ev);
                    if (_claimedWorldItemKeys.Add(key))
                    {
                        _claimedWorldItems.Add(ev);
                        _appliedClaimsInCurrentRoom.Add(key);
                        net.SendWorldItemClaim(ev.Kind, ev.Room, ev.Seed, ev.X, ev.Y, ev.ItemId);
                        Logger.Information("[NetMod][KeySync] Broadcasted key pickup key={Key} room={Room} at ({X},{Y})",
                            ev.ItemId, ev.Room, ev.X, ev.Y);
                    }
                }
            }
        };

        dc.en.inter.door.Hook_LockedDoorButton.onActivate += (orig, button, by, longPress) =>
        {
            var door = button?.door;
            bool wasClosed = door != null && door._closed;
            var keyId = door?.keyKind?.ToString() ?? string.Empty;

            orig(button, by, longPress);

            if (!_applyingRemoteWorldItemClaim &&
                wasClosed &&
                door != null &&
                !door._closed &&
                !string.IsNullOrWhiteSpace(keyId) &&
                by != null &&
                by.HashlinkPointer == me?.HashlinkPointer &&
                _teamNet is { IsAlive: true, HasRemote: true } net &&
                by._level?.map is { } map &&
                TryGetLocalLevelContext(out var levelId, out var branch))
            {
                var room = PortableCore.InteractionState.ContextKey(levelId, branch);
                var ev = new WorldItemClaimEvent(WorldItemKindKeySpend, room, map.seed, door.cx, door.cy, keyId);
                var key = MakeWorldItemClaimKey(ev);
                if (_claimedWorldItemKeys.Add(key))
                {
                    _claimedWorldItems.Add(ev);
                    _appliedClaimsInCurrentRoom.Add(key);
                    net.SendWorldItemClaim(ev.Kind, ev.Room, ev.Seed, ev.X, ev.Y, ev.ItemId);
                    Logger.Information("[NetMod][KeySync] Broadcasted key spend key={Key} room={Room} at ({X},{Y})",
                        ev.ItemId, ev.Room, ev.X, ev.Y);
                }
            }
        };
    }

    private PendingWorldItemCheck? CreatePendingWorldItemCheck(string kind, dc.Entity entity, InventItem? item)
    {
        if (item == null || _teamNet is not { IsAlive: true, HasRemote: true })
            return null;
        if (entity._level?.map is not { } map || !TryGetLocalLevelContext(out var level, out var branch))
            return null;

        var itemId = SafeEquipmentItemId(item);
        if (string.IsNullOrEmpty(itemId))
            return null;

        return new PendingWorldItemCheck
        {
            Kind = kind,
            Entity = entity,
            Room = PortableCore.InteractionState.ContextKey(level, branch),
            Seed = map.seed,
            X = entity.cx,
            Y = entity.cy,
            ItemId = itemId,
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
            // Already consumed locally on this machine; never re-destroy anything nearby here.
            _appliedClaimsInCurrentRoom.Add(key);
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
                    bool isNewClaim = _claimedWorldItemKeys.Add(key);
                    if (isNewClaim)
                        _claimedWorldItems.Add(ev);

                    if (ev.Kind == WorldItemKindKeyGain || ev.Kind == WorldItemKindKeySpend)
                    {
                        if (isNewClaim)
                            ApplyRemoteKeyInventorySync(hero, ev);
                        if (ev.Kind == WorldItemKindKeyGain && !_appliedClaimsInCurrentRoom.Contains(key))
                        {
                            if (TryApplyRemoteWorldItemClaim(hero, ev))
                                _appliedClaimsInCurrentRoom.Add(key);
                        }
                        continue;
                    }

                    if (!_appliedClaimsInCurrentRoom.Contains(key))
                    {
                        if (TryApplyRemoteWorldItemClaim(hero, ev))
                            _appliedClaimsInCurrentRoom.Add(key);
                        else if (_unappliedRoomClaims.Count < 32)
                            _unappliedRoomClaims.Add((ev, now + 5000));
                    }
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(incoming);
            }
        }

        // Retry claims that arrived slightly before a chest finished spawning its ItemDrop (at most every 500ms).
        if (_unappliedRoomClaims.Count > 0 && now >= _nextUnappliedClaimRetryAt)
        {
            _nextUnappliedClaimRetryAt = now + 500;
            for (int i = _unappliedRoomClaims.Count - 1; i >= 0; i--)
            {
                var (ev, expiresAt) = _unappliedRoomClaims[i];
                var key = MakeWorldItemClaimKey(ev);
                if (_appliedClaimsInCurrentRoom.Contains(key) || now >= expiresAt)
                {
                    _unappliedRoomClaims.RemoveAt(i);
                    continue;
                }
                if (TryApplyRemoteWorldItemClaim(hero, ev))
                {
                    _appliedClaimsInCurrentRoom.Add(key);
                    _unappliedRoomClaims.RemoveAt(i);
                }
            }
        }

        // Only reconcile previously claimed items ONCE when entering a new room/sublevel
        // (never scan level.entities every frame, which caused micro-stutters and double-destroys).
        if (_claimedWorldItems.Count > 0 && hero._level?.map is { } map &&
            TryGetLocalLevelContext(out var level, out var branch))
        {
            var room = PortableCore.InteractionState.ContextKey(level, branch);
            if (_lastWorldItemReconcileSeed != map.seed ||
                !string.Equals(_lastWorldItemReconcileRoom, room, StringComparison.Ordinal))
            {
                _lastWorldItemReconcileSeed = map.seed;
                _lastWorldItemReconcileRoom = room;
                _appliedClaimsInCurrentRoom.Clear();

                for (int i = 0; i < _claimedWorldItems.Count; i++)
                {
                    var ev = _claimedWorldItems[i];
                    if (ev.Seed != map.seed || !string.Equals(ev.Room, room, StringComparison.Ordinal))
                        continue;
                    var key = MakeWorldItemClaimKey(ev);
                    if (_appliedClaimsInCurrentRoom.Contains(key))
                        continue;
                    if (TryApplyRemoteWorldItemClaim(hero, ev))
                        _appliedClaimsInCurrentRoom.Add(key);
                }
            }
        }
    }

    private bool TryApplyRemoteWorldItemClaim(Hero hero, WorldItemClaimEvent ev)
    {
        if (string.IsNullOrEmpty(ev.ItemId))
            return false;

        var level = hero._level;
        if (level?.entities == null || level.map == null)
            return false;
        if (level.map.seed != ev.Seed)
            return false;
        if (!TryGetLocalLevelContext(out var levelId, out var branch))
            return false;
        if (!string.Equals(PortableCore.InteractionState.ContextKey(levelId, branch), ev.Room, StringComparison.Ordinal))
            return false;

        _applyingRemoteWorldItemClaim = true;
        try
        {
            dc.Entity? bestExact = null;
            double bestExactDistSq = double.MaxValue;

            // Strict exact ItemId match only! Never fall back to destroying an unrelated nearby item
            // (which broke reward rooms where multiple items sit within 2-3 cells of each other).
            double maxExactRadiusSq = ev.Kind == WorldItemKindDrop ? 25.0 : 9.0; // 5 cells for ground drops, 3 for altars/shops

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
                    case WorldItemKindKeyGain when ent is ItemDrop keyDrop && keyDrop.item?.kind is InventItemKind.BagItem:
                        candidateItem = keyDrop.item;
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

                if (ev.Kind != WorldItemKindKeyGain && !IsSyncableEquipmentItem(candidateItem))
                    continue;

                var candidateId = SafeEquipmentItemId(candidateItem);
                if (!string.Equals(candidateId, ev.ItemId, StringComparison.Ordinal))
                    continue;

                double dx = ent.cx - ev.X;
                double dy = ent.cy - ev.Y;
                double distSq = dx * dx + dy * dy;
                if (distSq <= maxExactRadiusSq && distSq < bestExactDistSq)
                {
                    bestExact = ent;
                    bestExactDistSq = distSq;
                }
            }

            if (bestExact == null)
                return false;

            bestExact.destroy();

            Logger.Information("[NetMod][WorldItemSync] Removed remotely claimed {Kind} item={Item} at ({X},{Y})",
                ev.Kind, ev.ItemId, ev.X, ev.Y);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warning("[NetMod][WorldItemSync] Failed to remove remote {Kind} item={Item}: {Message}",
                ev.Kind, ev.ItemId, ex.Message);
            return false;
        }
        finally
        {
            _applyingRemoteWorldItemClaim = false;
        }
    }

    private void ApplyRemoteKeyInventorySync(Hero hero, WorldItemClaimEvent ev)
    {
        if (hero?.inventory == null || string.IsNullOrWhiteSpace(ev.ItemId))
            return;

        _applyingRemoteWorldItemClaim = true;
        try
        {
            var bagKind = new InventItemKind.BagItem(ev.ItemId.AsHaxeString());
            if (ev.Kind == WorldItemKindKeyGain)
            {
                var keyItem = new InventItem(bagKind);
                hero.inventory.add(keyItem);
                Logger.Information("[NetMod][KeySync] Granted shared key {Key} to local inventory", ev.ItemId);
            }
            else if (ev.Kind == WorldItemKindKeySpend)
            {
                hero.inventory.removeOne(ev.ItemId.AsHaxeString());
                Logger.Information("[NetMod][KeySync] Consumed shared key {Key} from local inventory", ev.ItemId);
            }

            bool hud = true, init = false, transform = false;
            try { hero.onEquipedItemsChange(ref hud, ref init, ref transform); } catch { }
        }
        catch (Exception ex)
        {
            Logger.Warning("[NetMod][KeySync] Failed to sync key {Kind} {Key}: {Message}", ev.Kind, ev.ItemId, ex.Message);
        }
        finally
        {
            _applyingRemoteWorldItemClaim = false;
        }
    }
}
}
