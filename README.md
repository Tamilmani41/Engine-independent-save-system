# Engine-Independent Save System

An engine-independent .NET 10 save library. V1 supplies validated JSON game saves and safe file storage; V2 adds fixed, application-configured save slots without introducing engine-specific types.

## Architecture

- `Models/` contains gameplay data, slot configuration, metadata, and result models.
- `Abstractions/` contains serialization, storage, and storage-factory contracts.
- `Serialization/` contains strict JSON serialization.
- `Storage/` contains bounded, temporary-file-backed local storage.
- `Services/` contains gameplay validation, `SaveService`, and `SaveManagementService`.

`SaveService` remains the single-save V1 API. `SaveManagementService` is the V2 entry point for slot-based saves.

## Slot setup

```csharp
var manager = new SaveManagementService(
    new SaveSlotConfiguration("Saves", slotCount: 3),
    new JsonSaveSerializer(),
    new FileSaveStorageFactory(),
    TimeProvider.System);

var initialization = await manager.InitializeAsync();
if (!initialization.IsSuccess)
    throw initialization.Diagnostic!;
```

Initialization is mandatory before any slot operation. It creates the root and `Metadata` directories, establishes slots logically, and never creates empty slot files. A failed initialization leaves the manager uninitialized; a later explicit initialization call can retry. Concurrent initialization calls share one operation. Non-fatal orphan-metadata cleanup failures appear in `initialization.Warnings`.

Slots are zero-based. Valid indices are `0` through `SlotCount - 1`; invalid indices throw `ArgumentOutOfRangeException` before storage or lock access.

## Slot files and occupancy

```text
Saves/
├── slot_0.json
├── slot_1.json
└── Metadata/
    ├── slot_0.json
    └── slot_1.json
```

Gameplay files determine occupancy. Metadata never makes a slot occupied. Empty slots have no required physical files. Reducing configured slot count merely makes higher slots inaccessible; their files remain untouched and become available again if the count is increased later.

## Saving, loading, and results

```csharp
var saveResult = await manager.SaveAsync(0, gameSaveData, allowOverwrite: false);
if (saveResult.Status == SaveSlotSaveStatus.OverwriteRequired)
{
    // Ask the game/user for explicit overwrite permission.
}

var loadResult = await manager.LoadAsync(0);
if (loadResult.Status == SaveSlotLoadStatus.Loaded)
{
    GameSaveData data = loadResult.SaveData!;
}
```

Expected states use structured results: empty slots, overwrite refusal, corrupted gameplay, unavailable metadata, and incomplete metadata cleanup. Infrastructure failures affecting gameplay storage still propagate. Corrupted gameplay is never deleted automatically.

Gameplay commits before metadata. Metadata contains only `SlotIndex`, UTC `CreatedAt`, UTC `LastSavedAt`, and gameplay `SaveVersion`. `SaveVersion` retains the V1 gameplay-format meaning; it is not a metadata-format version. New saves set both timestamps. Valid metadata preserves `CreatedAt` during overwrite. If metadata is missing or corrupt during an overwrite, the new gameplay save is retained, no replacement metadata is fabricated, and the result is `SavedWithMetadataUnavailable` with diagnostics.

## JSON, validation, and size limits

JSON rejects malformed input, unknown properties, and missing required properties. Gameplay data requires save version `1`, valid finite coordinates, unique non-empty enemy IDs, and exactly one position object matching each entity’s dimension.

`FileSaveStorage` limits reads to 10 MB by default. Configure a different positive limit through `FileSaveStorageFactory(maximumSaveFileSizeBytes)`.

## Reliability and concurrency

File writes use unique temporary files in the destination directory, then `File.Replace` or `File.Move`. A failed temporary write preserves the old gameplay file. Gameplay and metadata are independent commits and are not jointly atomic. A crash can leave temporary files; V2 intentionally does not recover stale files automatically.

All manager operations use a shared per-slot lock for the same normalized root path within the current process. Different slots can operate concurrently. Cross-process locking and symlink-alias coordination are deliberately unsupported.

Cancellation is cooperative through the temporary-write phase and until the commit check immediately before replacement. After commit begins, cancellation cannot roll back an already committed file.

## Deferred scope

Cloud storage, encryption, compression, backups, autosave, migrations, metadata repair, stale-temp recovery, cross-process locks, and game-engine adapters remain outside V2.
