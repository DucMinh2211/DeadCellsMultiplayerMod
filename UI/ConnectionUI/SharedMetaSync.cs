using System.Globalization;
using System.Text.Json;
using dc.hl.types;
using dc.tool;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    internal sealed record SharedMetaSnapshot(
        bool Replace,
        int[] Forge,
        string[] PermanentItems,
        Blueprint[] Items);

    private const int SharedMetaChunkChars = 8000;
    private const int SharedMetaMaxChunks = 256;
    private const int SharedMetaMaxBytes = 512 * 1024;

    private static readonly object s_sharedMetaLock = new();
    private static readonly Dictionary<int, ChunkAccumulator> s_incomingSharedMeta = new();
    private static SharedMetaSnapshot? s_pendingSharedMeta;
    private static SharedMetaSnapshot? s_lastHostNewGameMeta;
    private static byte[]? s_lastSentSharedMeta;
    private static bool s_sharedMetaHooksAttached;
    private static bool s_applyingSharedMeta;
    private static int? s_cachedPerkGroup;

    internal static void ResetSharedMetaSync()
    {
        lock (s_sharedMetaLock)
        {
            s_incomingSharedMeta.Clear();
            s_pendingSharedMeta = null;
            s_lastHostNewGameMeta = null;
            s_lastSentSharedMeta = null;
        }
    }

    internal static bool IsMutationItemId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        // Dead Cells mutation IDs in CDB use the "P_" prefix and share the Perk item group.
        if (id.StartsWith("P_", StringComparison.Ordinal))
            return true;

        try
        {
            var groups = EquipmentCatalog.Groups();
            if (!s_cachedPerkGroup.HasValue)
            {
                foreach (var sample in new[] { "P_Combo", "P_Vengeance", "P_Killer", "P_Gastronomy", "P_NoMercy", "P_Recovery" })
                {
                    if (groups.TryGetValue(sample, out var g))
                    {
                        s_cachedPerkGroup = g;
                        break;
                    }
                }
            }

            if (s_cachedPerkGroup.HasValue && groups.TryGetValue(id, out var itemGroup) && itemGroup == s_cachedPerkGroup.Value)
                return true;
        }
        catch
        {
        }

        return false;
    }

    internal static void InitializeSharedMetaHooks()
    {
        if (s_sharedMetaHooksAttached)
            return;
        s_sharedMetaHooksAttached = true;

        Hook_ItemMetaManager.unlockItem += (orig, meta, id) =>
        {
            var unlocked = orig(meta, id);
            if (unlocked && !s_applyingSharedMeta && !IsMutationItemId(id?.ToString()))
                BroadcastLocalSharedMetaChange(meta, "unlockItem");
            return unlocked;
        };

        Hook_ItemMetaManager.investOnItemProgress += (orig, meta, id) =>
        {
            var result = orig(meta, id);
            if (!s_applyingSharedMeta && !IsMutationItemId(id?.ToString()))
                BroadcastLocalSharedMetaChange(meta, "investOnItemProgress");
            return result;
        };

        Hook_ItemMetaManager.revealItem += (orig, meta, id, showAsNew) =>
        {
            var revealed = orig(meta, id, showAsNew);
            if (revealed && !s_applyingSharedMeta && !IsMutationItemId(id?.ToString()))
                BroadcastLocalSharedMetaChange(meta, "revealItem");
            return revealed;
        };

        Hook_ItemMetaManager.addPermanentItem += (orig, meta, id) =>
        {
            var added = orig(meta, id);
            if (added && !s_applyingSharedMeta)
                BroadcastLocalSharedMetaChange(meta, "addPermanentItem");
            return added;
        };

        Hook_ItemMetaManager.f_investOn += (orig, meta, upLevel) =>
        {
            var result = orig(meta, upLevel);
            if (!s_applyingSharedMeta)
                BroadcastLocalSharedMetaChange(meta, "f_investOn");
            return result;
        };
    }

    private static void BroadcastLocalSharedMetaChange(ItemMetaManager meta, string reason)
    {
        try
        {
            var net = NetRef;
            if (net == null || !net.IsAlive || !net.HasRemote)
                return;

            var liveUser = dc.pr.Game.Class.ME?.user;
            if (liveUser == null || liveUser.itemMeta?.HashlinkPointer != meta.HashlinkPointer)
                return;

            var snapshot = CaptureSharedMetaSnapshot(liveUser, replace: false);
            if (snapshot == null)
                return;

            SendSharedMetaSnapshot(net, snapshot, force: false);
            _log?.Information("[NetMod][SharedMeta] Broadcasted live meta update ({Reason}): {Runes} runes, {Items} items, forge=[{F1},{F2},{F3}]",
                reason, snapshot.PermanentItems.Length, snapshot.Items.Length,
                snapshot.Forge[0], snapshot.Forge[1], snapshot.Forge[2]);
        }
        catch (Exception ex)
        {
            _log?.Warning("[NetMod][SharedMeta] Failed to broadcast {Reason}: {Message}", reason, ex.Message);
        }
    }

    internal static void SendHostSharedMetaToClient(Action<string> directSend)
    {
        var net = NetRef;
        if (net == null || !net.IsAlive || !net.IsHost || directSend == null)
            return;

        try
        {
            var user = dc.pr.Game.Class.ME?.user ?? ResolveHostMenuUserForSharedMeta();
            if (user == null)
                return;

            var snapshot = CaptureSharedMetaSnapshot(user, replace: false);
            if (snapshot == null)
                return;

            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
            if (bytes.Length == 0 || bytes.Length > SharedMetaMaxBytes)
                return;

            var transferId = Guid.NewGuid().ToString("N");
            var base64 = Convert.ToBase64String(bytes);
            var count = Math.Max(1, (base64.Length + SharedMetaChunkChars - 1) / SharedMetaChunkChars);
            for (int i = 0; i < count; i++)
            {
                var start = i * SharedMetaChunkChars;
                var len = Math.Min(SharedMetaChunkChars, base64.Length - start);
                directSend(string.Create(CultureInfo.InvariantCulture, $"SMETA|{transferId}|{i}|{count}|{base64.Substring(start, len)}\n"));
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[NetMod][SharedMeta] Failed to send host meta to rejoining client: {Message}", ex.Message);
        }
    }

    internal static void BroadcastHostSharedMetaForLaunch(bool isNewGame)
    {
        var net = NetRef;
        if (net == null || !net.IsAlive || !net.IsHost)
            return;

        try
        {
            var user = dc.pr.Game.Class.ME?.user ?? ResolveHostMenuUserForSharedMeta();
            if (user == null)
                return;

            var snapshot = CaptureSharedMetaSnapshot(user, replace: isNewGame);
            if (snapshot == null)
                return;

            SendSharedMetaSnapshot(net, snapshot, force: true);
            _log?.Information("[NetMod][SharedMeta] Sent host meta snapshot (replace={Replace}): {Runes} runes, {Items} items, forge=[{F1},{F2},{F3}]",
                isNewGame, snapshot.PermanentItems.Length, snapshot.Items.Length,
                snapshot.Forge[0], snapshot.Forge[1], snapshot.Forge[2]);
        }
        catch (Exception ex)
        {
            _log?.Warning("[NetMod][SharedMeta] Failed to send host launch meta snapshot: {Message}", ex.Message);
        }
    }

    private static dc.User? ResolveHostMenuUserForSharedMeta()
    {
        var previous = _forceMultiplayerSaveStore;
        try
        {
            _forceMultiplayerSaveStore = true;
            int slot = ResolveSaveSlotNumber(null);
            bool includeUser = true;
            var slots = Save.Class.listSlots.Invoke(HaxeProxy.Runtime.Ref<bool>.From(ref includeUser));
            for (int i = 0; i < slots.length; i++)
            {
                var info = slots.getDyn(i);
                if (info.index == slot && info.user != null)
                    return info.user;
            }
        }
        catch
        {
        }
        finally
        {
            _forceMultiplayerSaveStore = previous;
        }
        return null;
    }

    internal static SharedMetaSnapshot? CaptureSharedMetaSnapshot(dc.User user, bool replace)
    {
        var meta = user?.itemMeta;
        if (meta == null)
            return null;

        var items = new List<Blueprint>();
        if (meta.itemProgress != null)
        {
            for (int i = 0; i < meta.itemProgress.length; i++)
            {
                if (meta.itemProgress.getDyn(i) is ItemProgress entry &&
                    entry.itemId?.ToString() is string id &&
                    !string.IsNullOrWhiteSpace(id) &&
                    !IsMutationItemId(id))
                {
                    items.Add(new Blueprint(id, entry.investedCells, entry.unlocked));
                }
            }
        }

        var runes = new HashSet<string>(StringComparer.Ordinal);
        if (meta.permanentItems != null)
        {
            for (int i = 0; i < meta.permanentItems.length; i++)
            {
                var raw = meta.permanentItems.getDyn(i)?.ToString();
                if (!string.IsNullOrWhiteSpace(raw) && !IsMutationItemId(raw))
                    runes.Add(raw);
            }
        }

        var forge = new int[3];
        if (meta.forgeInvestedCells != null)
        {
            for (int i = 1; i <= 3; i++)
                forge[i - 1] = (int)meta.f_getInvestedCells(i);
        }

        var sortedRunes = runes.ToArray();
        Array.Sort(sortedRunes, StringComparer.Ordinal);
        return new SharedMetaSnapshot(replace, forge, sortedRunes, items.ToArray());
    }

    private static void SendSharedMetaSnapshot(NetNode net, SharedMetaSnapshot snapshot, bool force)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        if (bytes.Length == 0 || bytes.Length > SharedMetaMaxBytes)
            return;

        lock (s_sharedMetaLock)
        {
            if (!force && s_lastSentSharedMeta != null && bytes.AsSpan().SequenceEqual(s_lastSentSharedMeta))
                return;
            s_lastSentSharedMeta = bytes;
        }

        var transferId = Guid.NewGuid().ToString("N");
        var base64 = Convert.ToBase64String(bytes);
        var count = Math.Max(1, (base64.Length + SharedMetaChunkChars - 1) / SharedMetaChunkChars);
        for (int i = 0; i < count; i++)
        {
            var start = i * SharedMetaChunkChars;
            var len = Math.Min(SharedMetaChunkChars, base64.Length - start);
            net.SendSharedMetaChunk(transferId, i, count, base64.Substring(start, len));
        }
    }

    internal static void ReceiveSharedMetaChunk(int senderId, string transferId, int index, int count, string chunk)
    {
        if (string.IsNullOrEmpty(transferId) || count <= 0 || count > SharedMetaMaxChunks || index < 0 || index >= count)
            return;

        byte[]? completed = null;
        lock (s_sharedMetaLock)
        {
            if (!s_incomingSharedMeta.TryGetValue(senderId, out var acc) ||
                !string.Equals(acc.TransferId, transferId, StringComparison.Ordinal) ||
                acc.Chunks.Length != count)
            {
                acc = new ChunkAccumulator { TransferId = transferId, Chunks = new string?[count] };
                s_incomingSharedMeta[senderId] = acc;
            }

            if (acc.Chunks[index] != null)
                return;

            acc.Chunks[index] = chunk ?? string.Empty;
            acc.Received++;
            if (acc.Received < count)
                return;

            s_incomingSharedMeta.Remove(senderId);
            try
            {
                completed = Convert.FromBase64String(string.Concat(acc.Chunks));
            }
            catch
            {
                return;
            }
        }

        if (completed == null || completed.Length == 0 || completed.Length > SharedMetaMaxBytes)
            return;

        try
        {
            var snapshot = JsonSerializer.Deserialize<SharedMetaSnapshot>(completed);
            if (snapshot == null || snapshot.Forge is not { Length: 3 } ||
                snapshot.Items is not { Length: <= 4096 } ||
                snapshot.PermanentItems is not { Length: <= 512 })
                return;

            lock (s_sharedMetaLock)
            {
                s_pendingSharedMeta = snapshot;
                if (snapshot.Replace)
                    s_lastHostNewGameMeta = snapshot;
            }

            MainThreadPump.EnqueueCriticalMainThreadCoalesced("meta:apply-shared", () =>
            {
                if (dc.pr.Game.Class.ME?.user is { } liveUser)
                    TryApplyPendingSharedMeta(liveUser, isNewGameInit: false);
            });
        }
        catch (Exception ex)
        {
            _log?.Warning("[NetMod][SharedMeta] Failed to parse incoming meta snapshot: {Message}", ex.Message);
        }
    }

    internal static void TryApplyPendingSharedMeta(dc.User user, bool isNewGameInit)
    {
        SharedMetaSnapshot? snapshot;
        lock (s_sharedMetaLock)
        {
            if (isNewGameInit)
            {
                snapshot = s_lastHostNewGameMeta ?? s_pendingSharedMeta;
                s_lastHostNewGameMeta = null;
                s_pendingSharedMeta = null;
            }
            else
            {
                snapshot = s_pendingSharedMeta;
                s_pendingSharedMeta = null;
            }
        }

        if (snapshot == null || user?.itemMeta is not { } meta)
            return;

        var replace = isNewGameInit && snapshot.Replace && _role == NetRole.Client;
        ApplySharedMetaSnapshotToUser(user, snapshot, replace);
    }

    internal static void ApplySharedMetaSnapshotToUser(dc.User user, SharedMetaSnapshot snapshot, bool replace)
    {
        if (user?.itemMeta is not { } meta)
            return;

        s_applyingSharedMeta = true;
        try
        {
            // 1. Legendary Forge tiers 1-3
            if (meta.forgeInvestedCells != null)
            {
                for (int i = 1; i <= 3; i++)
                {
                    var incoming = Math.Max(0, snapshot.Forge[i - 1]);
                    var current = (int)meta.f_getInvestedCells(i);
                    if (replace || incoming > current)
                        meta.forgeInvestedCells.set(i, incoming);
                }
            }

            // 2. Runes & Permanent Items
            if (meta.permanentItems != null)
            {
                if (replace)
                {
                    var desired = new HashSet<string>(snapshot.PermanentItems, StringComparer.Ordinal);
                    for (int i = meta.permanentItems.length - 1; i >= 0; i--)
                    {
                        var existing = meta.permanentItems.getDyn(i)?.ToString();
                        if (!string.IsNullOrWhiteSpace(existing) && !IsMutationItemId(existing) && !desired.Contains(existing))
                            meta.permanentItems.splice(i, 1);
                    }
                }

                var present = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < meta.permanentItems.length; i++)
                {
                    var existing = meta.permanentItems.getDyn(i)?.ToString();
                    if (!string.IsNullOrWhiteSpace(existing))
                        present.Add(existing);
                }

                foreach (var rune in snapshot.PermanentItems)
                {
                    if (string.IsNullOrWhiteSpace(rune) || IsMutationItemId(rune) || !present.Add(rune))
                        continue;
                    meta.permanentItems.push(rune.AsHaxeString());
                }
            }

            // 3. Collector Blueprints & Upgrades (strictly EXCLUDING Mutations/Perks!)
            if (meta.itemProgress != null)
            {
                var incomingMap = new Dictionary<string, Blueprint>(StringComparer.Ordinal);
                foreach (var bp in snapshot.Items)
                {
                    if (!string.IsNullOrWhiteSpace(bp.Id) && !IsMutationItemId(bp.Id))
                        incomingMap[bp.Id] = bp;
                }

                var entries = new Dictionary<string, ItemProgress>(StringComparer.Ordinal);
                for (int i = meta.itemProgress.length - 1; i >= 0; i--)
                {
                    if (meta.itemProgress.getDyn(i) is not ItemProgress entry || entry.itemId?.ToString() is not string id)
                        continue;
                    if (IsMutationItemId(id))
                        continue;

                    if (replace && !incomingMap.ContainsKey(id))
                    {
                        meta.itemProgress.splice(i, 1);
                        continue;
                    }

                    entries[id] = entry;
                }

                foreach (var bp in incomingMap.Values)
                {
                    if (!entries.TryGetValue(bp.Id, out var entry))
                    {
                        var hlId = bp.Id.AsHaxeString();
                        if (dc.Data.Class.item.byId.get(hlId) == null)
                            continue;
                        entry = new ItemProgress(hlId);
                        entry.__uid = NextHxbitUid();
                        meta.itemProgress.push(entry);
                        entries[bp.Id] = entry;
                    }

                    if (replace)
                    {
                        entry.unlocked = bp.Unlocked;
                        entry.investedCells = Math.Max(0, bp.Cells);
                    }
                    else
                    {
                        if (bp.Unlocked)
                            entry.unlocked = true;
                        if (bp.Cells > entry.investedCells)
                            entry.investedCells = bp.Cells;
                    }
                }
            }

            _log?.Information("[NetMod][SharedMeta] Applied shared meta (replace={Replace}): {Runes} runes, {Items} items",
                replace, snapshot.PermanentItems.Length, snapshot.Items.Length);
        }
        catch (Exception ex)
        {
            _log?.Warning("[NetMod][SharedMeta] Failed to apply shared meta: {Message}", ex.Message);
        }
        finally
        {
            s_applyingSharedMeta = false;
        }
    }
}
