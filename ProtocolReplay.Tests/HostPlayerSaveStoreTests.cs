using System.Text.Json;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class HostPlayerSaveStoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dcmm-host-players-").FullName;

    [Fact]
    public void NormalizePlayerKeyIsDeterministicSafeAndSeparatesPlayers()
    {
        var alice1 = HostPlayerSaveStore.NormalizePlayerKey("Alice");
        var alice2 = HostPlayerSaveStore.NormalizePlayerKey("  alice  ");
        var bob = HostPlayerSaveStore.NormalizePlayerKey("Bob");
        var vn = HostPlayerSaveStore.NormalizePlayerKey("Khánh 123");

        Assert.Equal(alice1, alice2);
        Assert.NotEqual(alice1, bob);
        Assert.NotEqual(alice1, vn);
        Assert.DoesNotContain(' ', vn);
        Assert.DoesNotContain('/', vn);
        Assert.DoesNotContain('\\', vn);
        Assert.StartsWith("alice_", alice1, StringComparison.Ordinal);
    }

    [Fact]
    public void EachPlayerHasIsolatedCharacterAndProfileOnHost()
    {
        var worldId = Guid.NewGuid();
        var aliceKey = new CharacterKey(worldId, 0, 11111);
        var bobKey = new CharacterKey(worldId, 0, 11111);

        var aliceChar = new ClientCharacter(aliceKey, 80, 120, 2, 25, 4, 2, 1, 0, 500, 0, 1, 10, [1, 2, 3]);
        var bobChar = new ClientCharacter(bobKey, 45, 200, 3, 99, 1, 7, 2, 3, 1200, 0, 0, 15, [9, 8, 7, 6]);

        HostPlayerSaveStore.SavePlayerCharacter(_folder, "Alice", ClientCharacterStore.Encode(aliceChar));
        HostPlayerSaveStore.SavePlayerCharacter(_folder, "Bob", ClientCharacterStore.Encode(bobChar));

        var aliceProf = new LobbySession.SlotProgress(0, [10, 0, 0], [new("BroadSword", 0, true)], 5, 1, ["jump"], 1);
        var bobProf = new LobbySession.SlotProgress(2, [50, 20, 0], [new("IceBow", 15, false)], 12, 4, ["roll"], 3);

        HostPlayerSaveStore.SavePlayerProfile(_folder, "Alice", JsonSerializer.SerializeToUtf8Bytes(aliceProf));
        HostPlayerSaveStore.SavePlayerProfile(_folder, "Bob", JsonSerializer.SerializeToUtf8Bytes(bobProf));

        var aliceLoadedChar = ClientCharacterStore.DecodeBytes(
            HostPlayerSaveStore.LoadPlayerCharacterBytes(_folder, "Alice", worldId, 11111)!);
        var bobLoadedChar = ClientCharacterStore.DecodeBytes(
            HostPlayerSaveStore.LoadPlayerCharacterBytes(_folder, "Bob", worldId, 11111)!);

        Assert.Equal(80, aliceLoadedChar.Life);
        Assert.Equal(new byte[] { 1, 2, 3 }, aliceLoadedChar.Inventory);
        Assert.Equal(45, bobLoadedChar.Life);
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, bobLoadedChar.Inventory);

        var aliceLoadedProf = LobbySession.SlotProgress.ReadAnySlot(
            HostPlayerSaveStore.LoadPlayerProfileBytes(_folder, "Alice")!)!;
        var bobLoadedProf = LobbySession.SlotProgress.ReadAnySlot(
            HostPlayerSaveStore.LoadPlayerProfileBytes(_folder, "Bob")!)!;

        Assert.Equal(5, aliceLoadedProf.StartedRuns);
        Assert.Equal("BroadSword", Assert.Single(aliceLoadedProf.Items).Id);
        Assert.Equal(12, bobLoadedProf.StartedRuns);
        Assert.Equal("IceBow", Assert.Single(bobLoadedProf.Items).Id);
    }

    [Fact]
    public void CharacterFallbackToLatestSurvivesSeedRerollAndCrossSlotLoad()
    {
        var worldId = Guid.NewGuid();
        var original = new ClientCharacter(new CharacterKey(worldId, 1, 10001), 90, 150, 2, 10, 3, 3, 3, 0, 300, 0, 0, 5, [4, 5]);
        HostPlayerSaveStore.SavePlayerCharacter(_folder, "GuestOne", ClientCharacterStore.Encode(original));

        // Seed changed mid-run (e.g. 20002 instead of 10001): latest checkpoint for the world is still found.
        var loadedBytes = HostPlayerSaveStore.LoadPlayerCharacterBytes(_folder, "GuestOne", worldId, 20002);
        Assert.NotNull(loadedBytes);

        // Simulate client receiving the payload via PLOAD and restoring onto a different local slot (slot 4).
        LobbySession.ResetHostPlayerSaveSync();
        var b64 = Convert.ToBase64String(loadedBytes!);
        LobbySession.ReceivePlayerLoadChunkFromHost(LobbySession.PlayerSaveKindCharacter, "tx1", 0, 1, b64);

        Assert.True(LobbySession.TryGetHostSyncedCharacter(worldId, targetSlot: 4, targetSeed: 20002, out var restored));
        Assert.NotNull(restored);
        Assert.Equal(new CharacterKey(worldId, 4, 20002), restored!.Key);
        Assert.Equal(90, restored.Life);
        Assert.Equal(new byte[] { 4, 5 }, restored.Inventory);

        // Must never match a different world.
        Assert.False(LobbySession.TryGetHostSyncedCharacter(Guid.NewGuid(), targetSlot: 4, targetSeed: 20002, out _));
        LobbySession.ResetHostPlayerSaveSync();
    }

    [Fact]
    public void CorruptedOrTamperedCharacterAndProfileAreRejected()
    {
        var worldId = Guid.NewGuid();
        var valid = ClientCharacterStore.Encode(new ClientCharacter(new CharacterKey(worldId, 0, 1), 50, 100, 1, 0, 1, 1, 1, 0, 0, 0, 0, 1, [1]));
        valid[^1] ^= 0xFF;

        Assert.Throws<InvalidDataException>(() => HostPlayerSaveStore.SavePlayerCharacter(_folder, "Eve", valid));
        Assert.Throws<InvalidDataException>(() => HostPlayerSaveStore.SavePlayerProfile(_folder, "Eve", "{}"u8.ToArray()));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
