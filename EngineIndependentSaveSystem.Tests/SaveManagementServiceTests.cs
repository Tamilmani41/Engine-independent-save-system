using EngineIndependentSaveSystem.Models;
using EngineIndependentSaveSystem.Serialization;
using EngineIndependentSaveSystem.Services;
using EngineIndependentSaveSystem.Storage;
using Xunit;

namespace EngineIndependentSaveSystem.Tests;

public sealed class SaveManagementServiceTests
{
    [Fact]
    public void Configuration_RejectsNonPositiveSlotCounts()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SaveSlotConfiguration("saves", 0));
    }

    [Fact]
    public async Task OperationsRequireInitializationAndValidateIndices()
    {
        var root = CreateDirectory();
        try
        {
            var manager = CreateManager(root, 2);
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.IsSlotOccupiedAsync(0));
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.IsSlotOccupiedAsync(-1));
            Assert.True((await manager.InitializeAsync()).IsSuccess);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => manager.IsSlotOccupiedAsync(-1));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => manager.IsSlotOccupiedAsync(2));
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task CancellationBeforeGameplaySaveCommitPropagates()
    {
        var root = CreateDirectory();
        try
        {
            var manager = CreateManager(root, 1);
            await manager.InitializeAsync();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.SaveAsync(0, ValidSave(), false, cancellation.Token));
            Assert.False(await manager.IsSlotOccupiedAsync(0));
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task InitializationListsLogicalSlotsAndPreservesExistingFiles()
    {
        var root = CreateDirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "slot_4.json"), "outside-range");
            var manager = CreateManager(root, 2);
            var initialization = await manager.InitializeAsync();
            var slots = await manager.GetSlotsAsync();

            Assert.Empty(initialization.Warnings);
            Assert.Equal(2, slots.Count);
            Assert.All(slots, slot => Assert.False(slot.IsOccupied));
            Assert.Equal("outside-range", await File.ReadAllTextAsync(Path.Combine(root, "slot_4.json")));
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task SaveRequiresOverwriteAndPreservesCreatedAt()
    {
        var root = CreateDirectory();
        try
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var manager = CreateManager(root, 1, clock);
            await manager.InitializeAsync();
            var first = await manager.SaveAsync(0, ValidSave(), allowOverwrite: false);
            clock.Advance(TimeSpan.FromHours(1));
            var denied = await manager.SaveAsync(0, ValidSave(), allowOverwrite: false);
            var replacement = await manager.SaveAsync(0, ValidSave(), allowOverwrite: true);

            Assert.Equal(SaveSlotSaveStatus.Saved, first.Status);
            Assert.Equal(SaveSlotSaveStatus.OverwriteRequired, denied.Status);
            Assert.Equal(first.Metadata!.CreatedAt, replacement.Metadata!.CreatedAt);
            Assert.True(replacement.Metadata.LastSavedAt > first.Metadata.LastSavedAt);
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task MissingMetadataDoesNotPreventLoadingAndOverwriteReportsUnavailable()
    {
        var root = CreateDirectory();
        try
        {
            var manager = CreateManager(root, 1);
            await manager.InitializeAsync();
            await manager.SaveAsync(0, ValidSave(), false);
            File.Delete(Path.Combine(root, "Metadata", "slot_0.json"));

            var loaded = await manager.LoadAsync(0);
            var overwritten = await manager.SaveAsync(0, ValidSave(), true);

            Assert.Equal(SaveSlotLoadStatus.Loaded, loaded.Status);
            Assert.Null(loaded.Metadata);
            Assert.Equal(SaveSlotSaveStatus.SavedWithMetadataUnavailable, overwritten.Status);
            Assert.True(await manager.IsSlotOccupiedAsync(0));
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task DeleteIsIdempotentAndRemovesMetadata()
    {
        var root = CreateDirectory();
        try
        {
            var manager = CreateManager(root, 1);
            await manager.InitializeAsync();
            await manager.SaveAsync(0, ValidSave(), false);
            Assert.Equal(SaveSlotDeleteStatus.Deleted, (await manager.DeleteAsync(0)).Status);
            Assert.Equal(SaveSlotDeleteStatus.Empty, (await manager.DeleteAsync(0)).Status);
            Assert.False(await manager.IsSlotOccupiedAsync(0));
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task ManagersSharingARootCoordinateTheSameSlot()
    {
        var root = CreateDirectory();
        try
        {
            var first = CreateManager(root, 2); var second = CreateManager(root, 2);
            await Task.WhenAll(first.InitializeAsync(), second.InitializeAsync());
            await Task.WhenAll(first.SaveAsync(0, ValidSave(), false), second.SaveAsync(1, ValidSave(), false));
            Assert.True(await first.IsSlotOccupiedAsync(0));
            Assert.True(await second.IsSlotOccupiedAsync(1));
        }
        finally { Delete(root); }
    }

    private static SaveManagementService CreateManager(string root, int slots, TimeProvider? timeProvider = null) =>
        new(new SaveSlotConfiguration(root, slots), new JsonSaveSerializer(), new FileSaveStorageFactory(), timeProvider);
    private static GameSaveData ValidSave() => new()
    {
        SaveVersion = GameSaveData.CurrentSaveVersion,
        Player = new PlayerSaveData { PositionDimension = PositionDimension.TwoD, Position2D = new(1, 2), Health = 10, Score = 5 }
    };
    private static string CreateDirectory() { var path = Path.Combine(Path.GetTempPath(), $"save-slots-{Guid.NewGuid():N}"); Directory.CreateDirectory(path); return path; }
    private static void Delete(string path) { if (Directory.Exists(path)) Directory.Delete(path, true); }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset now = now;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan amount) => now = now.Add(amount);
    }
}
