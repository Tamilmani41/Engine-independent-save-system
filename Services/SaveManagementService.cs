using System.Collections.Concurrent;
using EngineIndependentSaveSystem.Abstractions;
using EngineIndependentSaveSystem.Models;

namespace EngineIndependentSaveSystem.Services;

/// <summary>Coordinates a fixed set of independently managed save slots.</summary>
public sealed class SaveManagementService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SlotLocks = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly SaveSlotConfiguration configuration;
    private readonly ISaveSerializer serializer;
    private readonly ISaveStorageFactory storageFactory;
    private readonly TimeProvider timeProvider;
    private readonly string rootDirectory;
    private readonly string metadataDirectory;
    private readonly object initializationSync = new();
    private Task<SaveInitializationResult>? initializationTask;
    private volatile bool initialized;
    private SaveInitializationResult? initializationResult;

    public SaveManagementService(SaveSlotConfiguration configuration, ISaveSerializer serializer, ISaveStorageFactory storageFactory, TimeProvider? timeProvider = null)
    {
        this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        this.serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
        this.storageFactory = storageFactory ?? throw new ArgumentNullException(nameof(storageFactory));
        this.timeProvider = timeProvider ?? TimeProvider.System;
        rootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuration.RootDirectory));
        metadataDirectory = Path.Combine(rootDirectory, "Metadata");
    }

    /// <summary>The number of configured, zero-based slots.</summary>
    public int SlotCount => configuration.SlotCount;

    /// <summary>Whether this manager has completed initialization successfully.</summary>
    public bool IsInitialized => initialized;

    public Task<SaveInitializationResult> InitializeAsync(CancellationToken cancellationToken = default)
    {
        Task<SaveInitializationResult> task;
        lock (initializationSync)
        {
            if (initialized) return Task.FromResult(initializationResult!);
            if (initializationTask?.IsCompleted == true) initializationTask = null;
            task = initializationTask ??= InitializeCoreAsync();
        }
        return task.WaitAsync(cancellationToken);
    }

    public Task<bool> IsSlotOccupiedAsync(int slotIndex, CancellationToken cancellationToken = default) =>
        ExecuteSlotAsync(slotIndex, async () => await GameplayStorage(slotIndex).ExistsAsync(cancellationToken), cancellationToken);

    public Task<SaveSlotInfo> GetSlotInfoAsync(int slotIndex, CancellationToken cancellationToken = default) =>
        ExecuteSlotAsync(slotIndex, () => GetSlotInfoCoreAsync(slotIndex, cancellationToken), cancellationToken);

    public async Task<IReadOnlyList<SaveSlotInfo>> GetAllSlotsAsync(CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        var slots = new List<SaveSlotInfo>(configuration.SlotCount);
        for (var index = 0; index < configuration.SlotCount; index++) slots.Add(await GetSlotInfoAsync(index, cancellationToken));
        return slots;
    }

    /// <summary>Returns every configured slot in ascending slot-index order.</summary>
    public Task<IReadOnlyList<SaveSlotInfo>> GetSlotsAsync(CancellationToken cancellationToken = default) =>
        GetAllSlotsAsync(cancellationToken);

    public Task<SaveSlotSaveResult> SaveAsync(int slotIndex, GameSaveData saveData, bool allowOverwrite, CancellationToken cancellationToken = default) =>
        ExecuteSlotAsync(slotIndex, () => SaveCoreAsync(slotIndex, saveData, allowOverwrite, cancellationToken), cancellationToken);

    public Task<SaveSlotLoadResult> LoadAsync(int slotIndex, CancellationToken cancellationToken = default) =>
        ExecuteSlotAsync(slotIndex, () => LoadCoreAsync(slotIndex, cancellationToken), cancellationToken);

    public Task<SaveSlotDeleteResult> DeleteAsync(int slotIndex, CancellationToken cancellationToken = default) =>
        ExecuteSlotAsync(slotIndex, () => DeleteCoreAsync(slotIndex, cancellationToken), cancellationToken);

    private async Task<SaveInitializationResult> InitializeCoreAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            Directory.CreateDirectory(rootDirectory);
            Directory.CreateDirectory(metadataDirectory);
            var warnings = new List<SaveInitializationWarning>();
            for (var index = 0; index < configuration.SlotCount; index++)
            {
                try
                {
                    await WithSlotLockAsync(index, async () =>
                    {
                        if (!await GameplayStorage(index).ExistsAsync(cancellationToken) && await MetadataStorage(index).ExistsAsync(cancellationToken)) await MetadataStorage(index).DeleteAsync(cancellationToken);
                        return true;
                    }, cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception) { warnings.Add(new SaveInitializationWarning(index, exception)); }
            }
            var result = new SaveInitializationResult(SaveInitializationStatus.Initialized, warnings);
            lock (initializationSync) { initialized = true; initializationResult = result; }
            return result;
        }
        catch (OperationCanceledException)
        {
            lock (initializationSync) { initializationTask = null; }
            throw;
        }
        catch (Exception exception)
        {
            var result = new SaveInitializationResult(SaveInitializationStatus.Failed, [], exception);
            lock (initializationSync) { initializationTask = null; }
            return result;
        }
    }

    private async Task<SaveSlotSaveResult> SaveCoreAsync(int index, GameSaveData data, bool allowOverwrite, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        var gameplay = GameplayStorage(index);
        var occupied = await gameplay.ExistsAsync(cancellationToken);
        if (occupied && !allowOverwrite) return new(index, SaveSlotSaveStatus.OverwriteRequired);

        SaveSlotMetadata? previousMetadata = null;
        Exception? metadataDiagnostic = null;
        if (occupied) (previousMetadata, metadataDiagnostic) = await TryReadMetadataAsync(index, cancellationToken);

        await new SaveService(serializer, gameplay).SaveAsync(data, cancellationToken);
        if (occupied && previousMetadata is null)
        {
            metadataDiagnostic ??= new InvalidDataException("Existing slot metadata is unavailable.");
            return new(index, SaveSlotSaveStatus.SavedWithMetadataUnavailable, null, metadataDiagnostic);
        }

        var now = timeProvider.GetUtcNow();
        var metadata = new SaveSlotMetadata { SlotIndex = index, CreatedAt = previousMetadata?.CreatedAt ?? now, LastSavedAt = now, SaveVersion = data.SaveVersion };
        try
        {
            await MetadataStorage(index).SaveAsync(serializer.Serialize(metadata), cancellationToken);
            return new(index, SaveSlotSaveStatus.Saved, metadata);
        }
        catch (OperationCanceledException exception) { return new(index, SaveSlotSaveStatus.SavedWithMetadataUnavailable, null, exception); }
        catch (Exception exception) { return new(index, SaveSlotSaveStatus.SavedWithMetadataUnavailable, null, exception); }
    }

    private async Task<SaveSlotLoadResult> LoadCoreAsync(int index, CancellationToken cancellationToken)
    {
        var gameplay = GameplayStorage(index);
        if (!await gameplay.ExistsAsync(cancellationToken))
        {
            var (orphanedMetadata, diagnostic) = await TryReadMetadataAsync(index, cancellationToken);
            if (orphanedMetadata is not null) diagnostic = new InvalidDataException("Metadata exists without gameplay data.");
            return new(index, SaveSlotLoadStatus.Empty, MetadataDiagnostic: diagnostic);
        }
        var (metadata, metadataDiagnostic) = await TryReadMetadataAsync(index, cancellationToken);
        try
        {
            var data = await new SaveService(serializer, gameplay).LoadAsync(cancellationToken);
            return data is null ? new(index, SaveSlotLoadStatus.Empty, MetadataDiagnostic: metadataDiagnostic) : new(index, SaveSlotLoadStatus.Loaded, data, metadata, MetadataDiagnostic: metadataDiagnostic);
        }
        catch (InvalidDataException exception) { return new(index, SaveSlotLoadStatus.Corrupted, Metadata: metadata, GameplayDiagnostic: exception, MetadataDiagnostic: metadataDiagnostic); }
    }

    private async Task<SaveSlotDeleteResult> DeleteCoreAsync(int index, CancellationToken cancellationToken)
    {
        var gameplay = GameplayStorage(index);
        var occupied = await gameplay.ExistsAsync(cancellationToken);
        if (occupied) await gameplay.DeleteAsync(cancellationToken);
        try
        {
            await MetadataStorage(index).DeleteAsync(cancellationToken);
            return new(index, occupied ? SaveSlotDeleteStatus.Deleted : SaveSlotDeleteStatus.Empty);
        }
        catch (OperationCanceledException exception) { return new(index, occupied ? SaveSlotDeleteStatus.DeletedWithMetadataCleanupIncomplete : SaveSlotDeleteStatus.EmptyWithMetadataCleanupIncomplete, exception); }
        catch (Exception exception) { return new(index, occupied ? SaveSlotDeleteStatus.DeletedWithMetadataCleanupIncomplete : SaveSlotDeleteStatus.EmptyWithMetadataCleanupIncomplete, exception); }
    }

    private async Task<SaveSlotInfo> GetSlotInfoCoreAsync(int index, CancellationToken cancellationToken)
    {
        var occupied = await GameplayStorage(index).ExistsAsync(cancellationToken);
        var (metadata, diagnostic) = await TryReadMetadataAsync(index, cancellationToken);
        if (!occupied && metadata is not null) diagnostic = new InvalidDataException("Metadata exists without gameplay data.");
        return new(
            index,
            occupied,
            metadata is not null,
            metadata?.CreatedAt,
            metadata?.LastSavedAt,
            metadata?.SaveVersion,
            diagnostic);
    }

    private async Task<(SaveSlotMetadata? Metadata, Exception? Diagnostic)> TryReadMetadataAsync(int index, CancellationToken cancellationToken)
    {
        try
        {
            var text = await MetadataStorage(index).LoadAsync(cancellationToken);
            if (text is null) return (null, null);
            var metadata = serializer.Deserialize<SaveSlotMetadata>(text);
            if (metadata.SlotIndex != index || metadata.SaveVersion != GameSaveData.CurrentSaveVersion || metadata.CreatedAt.Offset != TimeSpan.Zero || metadata.LastSavedAt.Offset != TimeSpan.Zero)
                throw new InvalidDataException("Slot metadata is inconsistent.");
            return (metadata, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) { return (null, exception); }
    }

    private ISaveStorage GameplayStorage(int index) => storageFactory.Create(Path.Combine(rootDirectory, $"slot_{index}.json"));
    private ISaveStorage MetadataStorage(int index) => storageFactory.Create(Path.Combine(metadataDirectory, $"slot_{index}.json"));
    private Task<T> ExecuteSlotAsync<T>(int index, Func<Task<T>> action, CancellationToken cancellationToken)
    {
        EnsureInitialized(); ValidateIndex(index); return WithSlotLockAsync(index, action, cancellationToken);
    }
    private async Task<T> WithSlotLockAsync<T>(int index, Func<Task<T>> action, CancellationToken cancellationToken)
    {
        var gate = SlotLocks.GetOrAdd(Path.Combine(rootDirectory, $"slot_{index}.json"), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try { return await action(); } 
        finally { gate.Release(); }
    }
    private void ValidateIndex(int index) { if ((uint)index >= (uint)configuration.SlotCount) throw new ArgumentOutOfRangeException(nameof(index)); }
    private void EnsureInitialized() { if (!initialized) throw new InvalidOperationException("InitializeAsync must complete successfully before slot operations."); }
}
