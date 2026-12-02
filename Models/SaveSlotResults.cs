namespace EngineIndependentSaveSystem.Models;

public enum SaveInitializationStatus { Initialized, Failed }
public enum SaveSlotMetadataAvailability { Available, Unavailable }
public enum SaveSlotSaveStatus { Saved, OverwriteRequired, SavedWithMetadataUnavailable }
public enum SaveSlotLoadStatus { Empty, Loaded, Corrupted }
public enum SaveSlotDeleteStatus { Deleted, Empty, DeletedWithMetadataCleanupIncomplete, EmptyWithMetadataCleanupIncomplete }

public sealed record SaveInitializationWarning(int SlotIndex, Exception Diagnostic);
public sealed record SaveInitializationResult(SaveInitializationStatus Status, IReadOnlyList<SaveInitializationWarning> Warnings, Exception? Diagnostic = null)
{
    public bool IsSuccess => Status == SaveInitializationStatus.Initialized;
}

/// <summary>
/// An immutable, non-loading snapshot of a configured slot. Metadata fields are
/// populated only when the metadata file was successfully read and validated.
/// </summary>
public sealed record SaveSlotInfo(
    int SlotIndex,
    bool IsOccupied,
    bool MetadataAvailable,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? LastSavedAt,
    int? SaveVersion,
    Exception? Diagnostic = null);
public sealed record SaveSlotSaveResult(int SlotIndex, SaveSlotSaveStatus Status, SaveSlotMetadata? Metadata = null, Exception? Diagnostic = null);
public sealed record SaveSlotLoadResult(int SlotIndex, SaveSlotLoadStatus Status, GameSaveData? SaveData = null, SaveSlotMetadata? Metadata = null, Exception? GameplayDiagnostic = null, Exception? MetadataDiagnostic = null);
public sealed record SaveSlotDeleteResult(int SlotIndex, SaveSlotDeleteStatus Status, Exception? Diagnostic = null);
