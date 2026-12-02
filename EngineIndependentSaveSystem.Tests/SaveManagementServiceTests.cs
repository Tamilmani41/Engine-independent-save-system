using EngineIndependentSaveSystem.Abstractions;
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
            Assert.False(manager.IsInitialized);
            Assert.Equal(2, manager.SlotCount);
            var initialization = await manager.InitializeAsync();
            var slots = await manager.GetAllSlotsAsync();

            Assert.Empty(initialization.Warnings);
            Assert.Equal(2, slots.Count);
            Assert.True(manager.IsInitialized);
            Assert.Equal(new[] { 0, 1 }, slots.Select(slot => slot.SlotIndex));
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
    public async Task SlotInfoExposesMetadataFieldsWithoutLoadingGameplay()
    {
        var root = CreateDirectory();
        try
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
            var manager = CreateManager(root, 2, clock);
            await manager.InitializeAsync();
            await manager.SaveAsync(1, ValidSave(), false);

            var populated = await manager.GetSlotInfoAsync(1);
            var empty = await manager.GetSlotInfoAsync(0);

            Assert.True(populated.IsOccupied);
            Assert.True(populated.MetadataAvailable);
            Assert.Equal(clock.GetUtcNow(), populated.CreatedAt);
            Assert.Equal(clock.GetUtcNow(), populated.LastSavedAt);
            Assert.Equal(GameSaveData.CurrentSaveVersion, populated.SaveVersion);
            Assert.Null(populated.Diagnostic);
            Assert.False(empty.IsOccupied);
            Assert.False(empty.MetadataAvailable);
            Assert.Null(empty.CreatedAt);
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task MetadataFailuresAreReportedWithoutDiscardingCommittedGameplay()
    {
        var root = CreateDirectory();
        var factory = new FaultingMetadataStorageFactory { FailMetadataSave = true };
        try
        {
            var manager = new SaveManagementService(new SaveSlotConfiguration(root, 1), new JsonSaveSerializer(), factory);
            await manager.InitializeAsync();

            var result = await manager.SaveAsync(0, ValidSave(), false);
            var load = await manager.LoadAsync(0);

            Assert.Equal(SaveSlotSaveStatus.SavedWithMetadataUnavailable, result.Status);
            Assert.IsType<IOException>(result.Diagnostic);
            Assert.True(await manager.IsSlotOccupiedAsync(0));
            Assert.Equal(SaveSlotLoadStatus.Loaded, load.Status);
            Assert.Null(load.Metadata);
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task DeleteReportsIncompleteMetadataCleanupAndRetriesItLater()
    {
        var root = CreateDirectory();
        var factory = new FaultingMetadataStorageFactory();
        try
        {
            var manager = new SaveManagementService(new SaveSlotConfiguration(root, 1), new JsonSaveSerializer(), factory);
            await manager.InitializeAsync();
            await manager.SaveAsync(0, ValidSave(), false);
            factory.FailMetadataDelete = true;

            var incomplete = await manager.DeleteAsync(0);
            factory.FailMetadataDelete = false;
            var retry = await manager.DeleteAsync(0);

            Assert.Equal(SaveSlotDeleteStatus.DeletedWithMetadataCleanupIncomplete, incomplete.Status);
            Assert.IsType<IOException>(incomplete.Diagnostic);
            Assert.False(await manager.IsSlotOccupiedAsync(0));
            Assert.Equal(SaveSlotDeleteStatus.Empty, retry.Status);
            Assert.False(File.Exists(Path.Combine(root, "Metadata", "slot_0.json")));
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task MissingOrCorruptedMetadataIsExposedWithoutChangingOccupancy()
    {
        var root = CreateDirectory();
        try
        {
            var manager = CreateManager(root, 1);
            await manager.InitializeAsync();
            await manager.SaveAsync(0, ValidSave(), false);
            await File.WriteAllTextAsync(Path.Combine(root, "Metadata", "slot_0.json"), "{ invalid");

            var info = await manager.GetSlotInfoAsync(0);
            var load = await manager.LoadAsync(0);
            var overwrite = await manager.SaveAsync(0, ValidSave(), true);

            Assert.True(info.IsOccupied);
            Assert.False(info.MetadataAvailable);
            Assert.Null(info.CreatedAt);
            Assert.NotNull(info.Diagnostic);
            Assert.Equal(SaveSlotLoadStatus.Loaded, load.Status);
            Assert.NotNull(load.MetadataDiagnostic);
            Assert.Equal(SaveSlotSaveStatus.SavedWithMetadataUnavailable, overwrite.Status);
            Assert.NotNull(overwrite.Diagnostic);
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task SlotCountChangesDoNotModifyOutOfRangeFiles()
    {
        var root = CreateDirectory();
        try
        {
            var larger = CreateManager(root, 3);
            await larger.InitializeAsync();
            await larger.SaveAsync(2, ValidSave(), false);

            var smaller = CreateManager(root, 2);
            await smaller.InitializeAsync();
            Assert.Equal(2, (await smaller.GetAllSlotsAsync()).Count);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => smaller.LoadAsync(2));

            var expandedAgain = CreateManager(root, 3);
            await expandedAgain.InitializeAsync();
            Assert.Equal(SaveSlotLoadStatus.Loaded, (await expandedAgain.LoadAsync(2)).Status);
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task InitializationCleansOrphanedMetadataAndReportsCleanupFailures()
    {
        var root = CreateDirectory();
        var factory = new FaultingMetadataStorageFactory { FailMetadataDeleteForSlot = 1 };
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Metadata"));
            var serializer = new JsonSaveSerializer();
            await File.WriteAllTextAsync(Path.Combine(root, "Metadata", "slot_0.json"), serializer.Serialize(Metadata(0)));
            await File.WriteAllTextAsync(Path.Combine(root, "Metadata", "slot_1.json"), serializer.Serialize(Metadata(1)));
            var manager = new SaveManagementService(new SaveSlotConfiguration(root, 2), serializer, factory);

            var initialization = await manager.InitializeAsync();
            var cleaned = await manager.GetSlotInfoAsync(0);
            var retained = await manager.GetSlotInfoAsync(1);

            Assert.True(initialization.IsSuccess);
            Assert.Single(initialization.Warnings);
            Assert.False(File.Exists(Path.Combine(root, "Metadata", "slot_0.json")));
            Assert.False(cleaned.IsOccupied);
            Assert.False(cleaned.MetadataAvailable);
            Assert.False(retained.IsOccupied);
            Assert.True(retained.MetadataAvailable);
            Assert.NotNull(retained.Diagnostic);
        }
        finally { Delete(root); }
    }


    [Fact]
    public async Task ManagersSharingARootSerializeOperationsOnTheSameSlot()
    {
        var root = CreateDirectory();
        var factory = new ControlledStorageFactory();

        try
        {
            var first = new SaveManagementService(
                new SaveSlotConfiguration(root, 1),
                new JsonSaveSerializer(),factory);

            var second = new SaveManagementService(
                new SaveSlotConfiguration(root, 1),
                new JsonSaveSerializer(),factory);

            await Task.WhenAll(
            first.InitializeAsync(),
            second.InitializeAsync());

            var firstSave = first.SaveAsync(0, ValidSave(), false);

            await factory.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var secondOperation = second.IsSlotOccupiedAsync(0);

            var completed = await Task.WhenAny(
            factory.SecondOperationEntered.Task,
            Task.Delay(TimeSpan.FromMilliseconds(300)));

            Assert.NotSame(factory.SecondOperationEntered.Task,completed);

            factory.ReleaseSave.TrySetResult(true);

            Assert.Equal(SaveSlotSaveStatus.Saved,(await firstSave).Status);

            Assert.True(await secondOperation);
        }
        finally
        {
            factory.ReleaseSave.TrySetResult(true);
            Delete(root);
        }
    }

    [Fact]
    public async Task DifferentSlotsCanSaveIndependently()
    {
        var root = CreateDirectory();
        var factory = new ControlledStorageFactory();
        try
        {
            var manager = new SaveManagementService(new SaveSlotConfiguration(root, 2), new JsonSaveSerializer(), factory);
            await manager.InitializeAsync();
            var blockedSave = manager.SaveAsync(0, ValidSave(), false);
            await factory.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var otherSlotSave = manager.SaveAsync(1, ValidSave(), false);
            var completed = await Task.WhenAny(otherSlotSave, Task.Delay(TimeSpan.FromSeconds(2)));

            Assert.Same(otherSlotSave, completed);
            Assert.Equal(SaveSlotSaveStatus.Saved, (await otherSlotSave).Status);
            factory.ReleaseSave.TrySetResult(true);
            Assert.Equal(SaveSlotSaveStatus.Saved, (await blockedSave).Status);
        }
        finally
        {
            factory.ReleaseSave.TrySetResult(true);
            Delete(root);
        }
    }



    private static SaveManagementService CreateManager(string root, int slots, TimeProvider? timeProvider = null) =>
        new(new SaveSlotConfiguration(root, slots), new JsonSaveSerializer(), new FileSaveStorageFactory(), timeProvider);
    private static GameSaveData ValidSave() => new()
    {
        SaveVersion = GameSaveData.CurrentSaveVersion,
        Player = new PlayerSaveData { PositionDimension = PositionDimension.TwoD, Position2D = new(1, 2), Health = 10, Score = 5 }
    };
    private static SaveSlotMetadata Metadata(int slotIndex) => new()
    {
        SlotIndex = slotIndex,
        CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        LastSavedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        SaveVersion = GameSaveData.CurrentSaveVersion
    };
    private static string CreateDirectory() { var path = Path.Combine(Path.GetTempPath(), $"save-slots-{Guid.NewGuid():N}"); Directory.CreateDirectory(path); return path; }
    private static void Delete(string path) { if (Directory.Exists(path)) Directory.Delete(path, true); }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset now = now;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan amount) => now = now.Add(amount);
    }

    [Fact]
    public async Task ConcurrentInitializationSharesOneOperation()
    {
        var root = CreateDirectory();
        var factory = new ControlledInitializationStorageFactory();

        try
        {
            var manager = new SaveManagementService(new SaveSlotConfiguration(root, 1), new JsonSaveSerializer(), factory);

        // Caller 1 starts initialization.
        var firstCaller = manager.InitializeAsync();

        // Wait until initialization reaches controlled storage.
        await factory.GameplayExistsEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Caller 2 joins the same initialization.
        using var cancellation = new CancellationTokenSource();

        var secondCaller = manager.InitializeAsync(cancellation.Token);

        // Caller 3 also joins the same initialization.
        var thirdCaller = manager.InitializeAsync();

        // Cancel only caller 2's wait.
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondCaller);

        // The shared initialization must still be running.
        Assert.False(firstCaller.IsCompleted);
        Assert.False(thirdCaller.IsCompleted);

        // Only one initialization pass should have started.
        Assert.Equal(1, factory.GameplayExistsCallCount);

        // Allow the shared initialization to continue.
        factory.ReleaseGameplayExists.TrySetResult(true);

        var firstResult = await firstCaller;
        var thirdResult = await thirdCaller;

        Assert.True(firstResult.IsSuccess);
        Assert.True(thirdResult.IsSuccess);

        // No second initialization pass occurred.
        Assert.Equal(1, factory.GameplayExistsCallCount);

        // The manager is now usable.
        Assert.False(await manager.IsSlotOccupiedAsync(0));
    }
    finally
    {
        factory.ReleaseGameplayExists.TrySetResult(true);
        Delete(root);
    }
}


    [Fact]
    public async Task InitializationCanRetryAfterFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), $"save-slots-{Guid.NewGuid():N}");

        try
        {
            // Block directory creation with an existing file.
            await File.WriteAllTextAsync(root, "blocking file");

            var manager = CreateManager(root, 1);

            // First initialization must fail.
            var firstResult = await manager.InitializeAsync();

            Assert.False(firstResult.IsSuccess);
            Assert.NotNull(firstResult.Diagnostic);

            // Manager must remain uninitialized.
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.IsSlotOccupiedAsync(0));

            // Remove the blocking file.
            File.Delete(root);

            // Second initialization should retry.
            var secondResult = await manager.InitializeAsync();

            Assert.True(secondResult.IsSuccess);

            // The manager should now be usable.
            Assert.False(await manager.IsSlotOccupiedAsync(0));
        }
        finally
        {
            if (File.Exists(root))
                File.Delete(root);

            Delete(root);
        }
    }

}

public sealed class ControlledStorageFactory : ISaveStorageFactory
{
    private readonly FileSaveStorageFactory innerFactory = new();
    private int hasBlockedSave;

    public TaskCompletionSource<bool> SaveEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<bool> ReleaseSave { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<bool> SecondOperationEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ISaveStorage Create(string path)
    {
        var isGameplaySlotZero =
            Path.GetFileName(path) == "slot_0.json" &&
            Path.GetFileName(Path.GetDirectoryName(path)) != "Metadata";

        return new ControlledStorage(
            innerFactory.Create(path),
            this,
            isGameplaySlotZero);
    }

    private sealed class ControlledStorage(ISaveStorage inner, ControlledStorageFactory owner, bool isGameplaySlotZero) : ISaveStorage
    {
        public async Task SaveAsync(string data,CancellationToken cancellationToken = default)
        {
            if (isGameplaySlotZero &&
                Interlocked.CompareExchange(
                    ref owner.hasBlockedSave, 1, 0) == 0)
            {
                owner.SaveEntered.TrySetResult(true);
                await owner.ReleaseSave.Task.WaitAsync(cancellationToken);
            }

            await inner.SaveAsync(data, cancellationToken);
        }

        public async Task<string?> LoadAsync(CancellationToken cancellationToken = default) => await inner.LoadAsync(cancellationToken);

        public async Task<bool> ExistsAsync(CancellationToken cancellationToken = default)
        {
            if (isGameplaySlotZero &&
                owner.SaveEntered.Task.IsCompleted &&
                !owner.ReleaseSave.Task.IsCompleted)
            {
                owner.SecondOperationEntered.TrySetResult(true);
            }

            return await inner.ExistsAsync(cancellationToken);
        }

        public Task DeleteAsync(CancellationToken cancellationToken = default) => inner.DeleteAsync(cancellationToken);
    }
}

public sealed class ControlledInitializationStorageFactory : ISaveStorageFactory
{
    private readonly FileSaveStorageFactory innerFactory = new();

    private int gameplayExistsCallCount;

    public TaskCompletionSource<bool> GameplayExistsEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<bool> ReleaseGameplayExists { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int GameplayExistsCallCount => Volatile.Read(ref gameplayExistsCallCount);

    public ISaveStorage Create(string path)
    {
        var isGameplaySlotZero =
            Path.GetFileName(path) == "slot_0.json" &&
            Path.GetFileName(Path.GetDirectoryName(path)) != "Metadata";

        return new ControlledStorage(innerFactory.Create(path), this, isGameplaySlotZero);
    }

    private sealed class ControlledStorage(ISaveStorage inner, ControlledInitializationStorageFactory owner, bool isGameplaySlotZero) : ISaveStorage
    {
        public Task SaveAsync(string data,
            CancellationToken cancellationToken = default) => inner.SaveAsync(data, cancellationToken);

        public Task<string?> LoadAsync(CancellationToken cancellationToken = default) => inner.LoadAsync(cancellationToken);

        public async Task<bool> ExistsAsync(CancellationToken cancellationToken = default)
        {
            if (isGameplaySlotZero)
            {
                Interlocked.Increment(ref owner.gameplayExistsCallCount);

                if (!owner.GameplayExistsEntered.Task.IsCompleted)
                {
                    owner.GameplayExistsEntered.TrySetResult(true);

                    await owner.ReleaseGameplayExists.Task.WaitAsync(cancellationToken);
                }
            }

            return await inner.ExistsAsync(cancellationToken);
        }

        public Task DeleteAsync(
            CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(cancellationToken);
    }
}

public sealed class FaultingMetadataStorageFactory : ISaveStorageFactory
{
    private readonly FileSaveStorageFactory innerFactory = new();

    public bool FailMetadataSave { get; set; }
    public bool FailMetadataDelete { get; set; }
    public int? FailMetadataDeleteForSlot { get; set; }

    public ISaveStorage Create(string path)
    {
        var isMetadata = Path.GetFileName(Path.GetDirectoryName(path)) == "Metadata";
        var slotIndex = int.Parse(Path.GetFileNameWithoutExtension(path).AsSpan("slot_".Length));
        return new FaultingStorage(innerFactory.Create(path), this, isMetadata, slotIndex);
    }

    private sealed class FaultingStorage(
        ISaveStorage inner,
        FaultingMetadataStorageFactory owner,
        bool isMetadata,
        int slotIndex) : ISaveStorage
    {
        public Task SaveAsync(string data, CancellationToken cancellationToken = default)
        {
            if (isMetadata && owner.FailMetadataSave)
                throw new IOException("Injected metadata save failure.");

            return inner.SaveAsync(data, cancellationToken);
        }

        public Task<string?> LoadAsync(CancellationToken cancellationToken = default) =>
            inner.LoadAsync(cancellationToken);

        public Task<bool> ExistsAsync(CancellationToken cancellationToken = default) =>
            inner.ExistsAsync(cancellationToken);

        public Task DeleteAsync(CancellationToken cancellationToken = default)
        {
            if (isMetadata && (owner.FailMetadataDelete || owner.FailMetadataDeleteForSlot == slotIndex))
                throw new IOException("Injected metadata delete failure.");

            return inner.DeleteAsync(cancellationToken);
        }
    }
}
