using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeadCellsMultiplayerMod;

/// <summary>
/// Per-player save storage hosted on the host machine under <c>MSave/players/&lt;playerKey&gt;/</c>.
/// Keeps each guest's permanent meta-progression (<c>profile.json</c>) and per-world run character
/// (<c>world-&lt;worldId&gt;-&lt;seed&gt;.character</c> / <c>world-&lt;worldId&gt;-latest.character</c>)
/// completely isolated from both the host's save and other guests' saves.
/// </summary>
internal static class HostPlayerSaveStore
{
    internal const int MaxCharacterBytes = 1024 * 1024;
    internal const int MaxProfileBytes = 512 * 1024;

    private sealed record PlayerMetadata(string Username, string PlayerKey, string UpdatedUtc, string? LastWorldId);

    internal static string NormalizePlayerKey(string? username)
    {
        var trimmed = (username ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            trimmed = "guest";

        var slug = new StringBuilder(32);
        foreach (var ch in trimmed)
        {
            if (slug.Length >= 24)
                break;

            var lower = char.ToLowerInvariant(ch);
            if ((lower >= 'a' && lower <= 'z') || (lower >= '0' && lower <= '9') || lower == '-' || lower == '_')
            {
                slug.Append(lower);
            }
            else if (char.IsWhiteSpace(ch) && slug.Length > 0 && slug[^1] != '_')
            {
                slug.Append('_');
            }
        }

        var prefix = slug.ToString().Trim('_');
        if (prefix.Length == 0)
            prefix = "player";

        var canonical = trimmed.ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        var suffix = Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
        return $"{prefix}_{suffix}";
    }

    internal static string GetPlayerDirectory(string rootFolder, string? username)
    {
        return Path.Combine(rootFolder, NormalizePlayerKey(username));
    }

    internal static ClientCharacter SavePlayerCharacter(string rootFolder, string? username, byte[] encodedBytes)
    {
        if (encodedBytes == null || encodedBytes.Length == 0 || encodedBytes.Length > MaxCharacterBytes)
            throw new InvalidDataException("Invalid character payload size");

        var state = ClientCharacterStore.DecodeBytes(encodedBytes);
        var playerDir = GetPlayerDirectory(rootFolder, username);
        Directory.CreateDirectory(playerDir);

        var worldTag = state.Key.World.ToString("N", CultureInfo.InvariantCulture);
        var exactPath = Path.Combine(playerDir, $"world-{worldTag}-{state.Key.Seed}.character");
        var latestPath = Path.Combine(playerDir, $"world-{worldTag}-latest.character");

        WriteAtomicWithBackup(exactPath, encodedBytes);
        WriteAtomicWithBackup(latestPath, encodedBytes);
        WriteMetadataSafe(playerDir, username, worldTag);
        return state;
    }

    internal static byte[]? LoadPlayerCharacterBytes(string rootFolder, string? username, Guid worldId, int? seed = null)
    {
        if (worldId == Guid.Empty)
            return null;

        var playerDir = GetPlayerDirectory(rootFolder, username);
        if (!Directory.Exists(playerDir))
            return null;

        var worldTag = worldId.ToString("N", CultureInfo.InvariantCulture);
        var candidates = new List<string>(4);
        if (seed.HasValue)
        {
            var exact = Path.Combine(playerDir, $"world-{worldTag}-{seed.Value}.character");
            candidates.Add(exact);
            candidates.Add(exact + ".bak");
        }

        var latest = Path.Combine(playerDir, $"world-{worldTag}-latest.character");
        candidates.Add(latest);
        candidates.Add(latest + ".bak");

        foreach (var path in candidates)
        {
            var bytes = TryReadValidCharacterBytes(path, worldId);
            if (bytes != null)
                return bytes;
        }

        return null;
    }

    internal static LobbySession.SlotProgress SavePlayerProfile(string rootFolder, string? username, byte[] profileJsonBytes)
    {
        if (profileJsonBytes == null || profileJsonBytes.Length == 0 || profileJsonBytes.Length > MaxProfileBytes)
            throw new InvalidDataException("Invalid profile payload size");

        var parsed = LobbySession.SlotProgress.ReadAnySlot(profileJsonBytes)
            ?? throw new InvalidDataException("Invalid player profile payload");

        var playerDir = GetPlayerDirectory(rootFolder, username);
        Directory.CreateDirectory(playerDir);

        var profilePath = Path.Combine(playerDir, "profile.json");
        WriteAtomicWithBackup(profilePath, profileJsonBytes);
        WriteMetadataSafe(playerDir, username, lastWorldId: null);
        return parsed;
    }

    internal static byte[]? LoadPlayerProfileBytes(string rootFolder, string? username)
    {
        var playerDir = GetPlayerDirectory(rootFolder, username);
        if (!Directory.Exists(playerDir))
            return null;

        var profilePath = Path.Combine(playerDir, "profile.json");
        foreach (var path in new[] { profilePath, profilePath + ".bak" })
        {
            if (!File.Exists(path))
                continue;
            try
            {
                var bytes = File.ReadAllBytes(path);
                if (LobbySession.SlotProgress.ReadAnySlot(bytes) != null)
                    return bytes;
            }
            catch
            {
            }
        }

        return null;
    }

    private static byte[]? TryReadValidCharacterBytes(string path, Guid expectedWorld)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            var parsed = ClientCharacterStore.DecodeBytes(bytes);
            return parsed.Key.World == expectedWorld ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteAtomicWithBackup(string path, byte[] bytes)
    {
        WriteAtomic(path, bytes);
        WriteAtomic(path + ".bak", bytes);
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static void WriteMetadataSafe(string playerDir, string? username, string? lastWorldId)
    {
        try
        {
            var metaPath = Path.Combine(playerDir, "player.json");
            string? preservedWorld = lastWorldId;
            if (preservedWorld == null && File.Exists(metaPath))
            {
                try
                {
                    var existing = JsonSerializer.Deserialize<PlayerMetadata>(File.ReadAllBytes(metaPath));
                    preservedWorld = existing?.LastWorldId;
                }
                catch
                {
                }
            }

            var display = string.IsNullOrWhiteSpace(username) ? "guest" : username.Trim();
            var meta = new PlayerMetadata(
                display,
                NormalizePlayerKey(display),
                DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                preservedWorld);
            WriteAtomic(metaPath, JsonSerializer.SerializeToUtf8Bytes(meta, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }
}

internal static partial class LobbySession
{
    internal const string PlayerSaveKindCharacter = "CHAR";
    internal const string PlayerSaveKindProfile = "PROF";
    private const int PlayerSaveChunkChars = 8000;
    private const int PlayerSaveMaxChunks = 512;

    private sealed class ChunkAccumulator
    {
        public string TransferId = string.Empty;
        public string?[] Chunks = Array.Empty<string?>();
        public int Received;
    }

    private static readonly object s_playerSaveSyncLock = new();
    private static readonly Dictionary<(int ClientId, string Kind), ChunkAccumulator> s_hostIncomingPlayerSaves = new();
    private static readonly Dictionary<string, ChunkAccumulator> s_clientIncomingPlayerLoads = new(StringComparer.Ordinal);
    private static byte[]? s_lastUploadedCharacter;
    private static byte[]? s_lastUploadedProfile;
    private static ClientCharacter? s_hostSyncedCharacter;
    private static SlotProgress? s_hostSyncedProfile;

    internal static string HostPlayersSaveFolder => GetAbsoluteSavePath(MultiplayerSaveFolderName + "/players");

    internal static void ResetClientCharacterUploadCache()
    {
        lock (s_playerSaveSyncLock)
        {
            s_lastUploadedCharacter = null;
        }
    }

    internal static void ResetHostPlayerSaveSync()
    {
        lock (s_playerSaveSyncLock)
        {
            s_hostIncomingPlayerSaves.Clear();
            s_clientIncomingPlayerLoads.Clear();
            s_lastUploadedCharacter = null;
            s_lastUploadedProfile = null;
            s_hostSyncedCharacter = null;
            s_hostSyncedProfile = null;
        }
    }

    // --------------------------------------------------------- client -> host

    internal static void UploadClientCharacterToHost(byte[] encodedBytes)
    {
        if (encodedBytes == null || encodedBytes.Length == 0 || encodedBytes.Length > HostPlayerSaveStore.MaxCharacterBytes)
            return;

        var net = NetRef;
        if (net == null || !net.IsAlive || net.IsHost || _role != NetRole.Client)
            return;

        lock (s_playerSaveSyncLock)
        {
            if (s_lastUploadedCharacter != null && encodedBytes.AsSpan().SequenceEqual(s_lastUploadedCharacter))
                return;
            s_lastUploadedCharacter = (byte[])encodedBytes.Clone();
        }

        SendChunkedPlayerSave(PlayerSaveKindCharacter, encodedBytes, (kind, id, idx, count, chunk) =>
            net.SendPlayerSaveChunkToHost(kind, id, idx, count, chunk));
    }

    internal static void UploadClientProfileToHost(byte[] profileJsonBytes)
    {
        if (profileJsonBytes == null || profileJsonBytes.Length == 0 || profileJsonBytes.Length > HostPlayerSaveStore.MaxProfileBytes)
            return;

        var net = NetRef;
        if (net == null || !net.IsAlive || net.IsHost || _role != NetRole.Client)
            return;

        lock (s_playerSaveSyncLock)
        {
            if (s_lastUploadedProfile != null && profileJsonBytes.AsSpan().SequenceEqual(s_lastUploadedProfile))
                return;
            s_lastUploadedProfile = (byte[])profileJsonBytes.Clone();
        }

        SendChunkedPlayerSave(PlayerSaveKindProfile, profileJsonBytes, (kind, id, idx, count, chunk) =>
            net.SendPlayerSaveChunkToHost(kind, id, idx, count, chunk));
    }

    internal static void ReceivePlayerSaveChunkFromClient(
        int clientId,
        string? username,
        string kind,
        string transferId,
        int index,
        int count,
        string chunk)
    {
        if (clientId <= 0 || string.IsNullOrEmpty(transferId) || count <= 0 || count > PlayerSaveMaxChunks || index < 0 || index >= count)
            return;
        if (kind != PlayerSaveKindCharacter && kind != PlayerSaveKindProfile)
            return;

        byte[]? completed = null;
        lock (s_playerSaveSyncLock)
        {
            var key = (clientId, kind);
            if (!s_hostIncomingPlayerSaves.TryGetValue(key, out var acc) ||
                !string.Equals(acc.TransferId, transferId, StringComparison.Ordinal) ||
                acc.Chunks.Length != count)
            {
                acc = new ChunkAccumulator { TransferId = transferId, Chunks = new string?[count] };
                s_hostIncomingPlayerSaves[key] = acc;
            }

            if (acc.Chunks[index] != null)
                return;

            acc.Chunks[index] = chunk ?? string.Empty;
            acc.Received++;
            if (acc.Received < count)
                return;

            s_hostIncomingPlayerSaves.Remove(key);
            try
            {
                completed = Convert.FromBase64String(string.Concat(acc.Chunks));
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod][PlayerSave] Failed to decode {Kind} from client {ClientId}: {Message}", kind, clientId, ex.Message);
                return;
            }
        }

        if (completed == null)
            return;

        var resolvedName = string.IsNullOrWhiteSpace(username) ? $"client_{clientId}" : username.Trim();
        try
        {
            EnsureMultiplayerSaveFolderExists();
            if (kind == PlayerSaveKindCharacter)
            {
                var saved = HostPlayerSaveStore.SavePlayerCharacter(HostPlayersSaveFolder, resolvedName, completed);
                _log?.Information("[NetMod][PlayerSave] Saved character for player '{Player}' (world={World}, seed={Seed}, {Bytes} bytes)",
                    resolvedName, saved.Key.World.ToString("N"), saved.Key.Seed, completed.Length);
            }
            else
            {
                var saved = HostPlayerSaveStore.SavePlayerProfile(HostPlayersSaveFolder, resolvedName, completed);
                _log?.Information("[NetMod][PlayerSave] Saved profile for player '{Player}' ({Items} blueprints, runs={Runs})",
                    resolvedName, saved.Items.Length, saved.StartedRuns);
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[NetMod][PlayerSave] Rejected {Kind} save from player '{Player}': {Message}", kind, resolvedName, ex.Message);
        }
    }

    // --------------------------------------------------------- host -> client

    internal static void SendPlayerSavesToAllConnectedClients()
    {
        var net = NetRef;
        if (net == null || !net.IsAlive || !net.IsHost)
            return;

        var ids = new HashSet<int>();
        net.CopyConnectedClientIdsTo(ids);
        foreach (var clientId in ids)
        {
            net.TryGetRemoteUsername(clientId, out var username);
            SendPlayerSavesToClient(clientId, username);
        }
    }

    internal static void SendPlayerSavesToClient(int clientId, string? username, Action<string>? directSend = null)
    {
        var net = NetRef;
        if (net == null || !net.IsAlive || !net.IsHost || clientId <= 0)
            return;

        var resolvedName = string.IsNullOrWhiteSpace(username)
            ? (net.TryGetRemoteUsername(clientId, out var known) && !string.IsNullOrWhiteSpace(known) ? known : $"client_{clientId}")
            : username.Trim();

        Action<string> emit = directSend ?? (line => net.SendLineToClient(clientId, line));

        try
        {
            var profileBytes = HostPlayerSaveStore.LoadPlayerProfileBytes(HostPlayersSaveFolder, resolvedName);
            if (profileBytes != null)
            {
                SendChunkedPlayerSave(PlayerSaveKindProfile, profileBytes, (kind, id, idx, count, chunk) =>
                    emit(string.Create(CultureInfo.InvariantCulture, $"PLOAD|{kind}|{id}|{idx}|{count}|{chunk}\n")));
                _log?.Information("[NetMod][PlayerSave] Sent stored profile to player '{Player}' (client {ClientId}, {Bytes} bytes)",
                    resolvedName, clientId, profileBytes.Length);
            }

            var coopIdStr = MUser.GetCurrentCoopId();
            if (!string.IsNullOrWhiteSpace(coopIdStr) && Guid.TryParseExact(coopIdStr, "N", out var worldId) && worldId != Guid.Empty)
            {
                var charBytes = HostPlayerSaveStore.LoadPlayerCharacterBytes(HostPlayersSaveFolder, resolvedName, worldId);
                if (charBytes != null)
                {
                    SendChunkedPlayerSave(PlayerSaveKindCharacter, charBytes, (kind, id, idx, count, chunk) =>
                        emit(string.Create(CultureInfo.InvariantCulture, $"PLOAD|{kind}|{id}|{idx}|{count}|{chunk}\n")));
                    _log?.Information("[NetMod][PlayerSave] Sent stored character to player '{Player}' (client {ClientId}, world={World}, {Bytes} bytes)",
                        resolvedName, clientId, coopIdStr, charBytes.Length);
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[NetMod][PlayerSave] Failed sending stored saves to player '{Player}': {Message}", resolvedName, ex.Message);
        }
    }

    internal static void ReceivePlayerLoadChunkFromHost(string kind, string transferId, int index, int count, string chunk)
    {
        if (string.IsNullOrEmpty(transferId) || count <= 0 || count > PlayerSaveMaxChunks || index < 0 || index >= count)
            return;
        if (kind != PlayerSaveKindCharacter && kind != PlayerSaveKindProfile)
            return;

        byte[]? completed = null;
        lock (s_playerSaveSyncLock)
        {
            if (!s_clientIncomingPlayerLoads.TryGetValue(kind, out var acc) ||
                !string.Equals(acc.TransferId, transferId, StringComparison.Ordinal) ||
                acc.Chunks.Length != count)
            {
                acc = new ChunkAccumulator { TransferId = transferId, Chunks = new string?[count] };
                s_clientIncomingPlayerLoads[kind] = acc;
            }

            if (acc.Chunks[index] != null)
                return;

            acc.Chunks[index] = chunk ?? string.Empty;
            acc.Received++;
            if (acc.Received < count)
                return;

            s_clientIncomingPlayerLoads.Remove(kind);
            try
            {
                completed = Convert.FromBase64String(string.Concat(acc.Chunks));
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod][PlayerSave] Failed to decode host {Kind} payload: {Message}", kind, ex.Message);
                return;
            }
        }

        if (completed == null)
            return;

        try
        {
            if (kind == PlayerSaveKindCharacter)
            {
                var state = ClientCharacterStore.DecodeBytes(completed);
                lock (s_playerSaveSyncLock)
                {
                    s_hostSyncedCharacter = state;
                }
                _log?.Information("[NetMod][PlayerSave] Received personal character save from host (world={World}, seed={Seed}, {Bytes} bytes)",
                    state.Key.World.ToString("N"), state.Key.Seed, completed.Length);
            }
            else
            {
                var profile = SlotProgress.ReadAnySlot(completed);
                if (profile != null)
                {
                    lock (s_playerSaveSyncLock)
                    {
                        s_hostSyncedProfile = profile;
                    }
                    _log?.Information("[NetMod][PlayerSave] Received personal profile from host ({Items} blueprints, runs={Runs})",
                        profile.Items.Length, profile.StartedRuns);
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[NetMod][PlayerSave] Host {Kind} payload was invalid: {Message}", kind, ex.Message);
        }
    }

    internal static SlotProgress? TryGetHostSyncedProfile()
    {
        lock (s_playerSaveSyncLock)
        {
            return s_hostSyncedProfile;
        }
    }

    internal static bool TryGetHostSyncedCharacter(Guid worldId, int targetSlot, int targetSeed, out ClientCharacter? character)
    {
        lock (s_playerSaveSyncLock)
        {
            if (s_hostSyncedCharacter is { } synced && synced.Key.World == worldId)
            {
                character = synced with { Key = new CharacterKey(worldId, targetSlot, targetSeed) };
                return true;
            }
        }

        character = null;
        return false;
    }

    private static void SendChunkedPlayerSave(
        string kind,
        byte[] bytes,
        Action<string, string, int, int, string> sendChunk)
    {
        var transferId = Guid.NewGuid().ToString("N");
        var base64 = Convert.ToBase64String(bytes);
        var count = Math.Max(1, (base64.Length + PlayerSaveChunkChars - 1) / PlayerSaveChunkChars);
        for (var i = 0; i < count; i++)
        {
            var start = i * PlayerSaveChunkChars;
            var len = Math.Min(PlayerSaveChunkChars, base64.Length - start);
            var chunk = base64.Substring(start, len);
            sendChunk(kind, transferId, i, count, chunk);
        }
    }
}
