# Engine-Independent Save System

An engine-independent .NET 10 library for validated JSON game saves. It has no Unity, Godot, Unreal, or other game-engine dependency.

V1 provides a single-save API (`SaveService`). V2 adds a fixed, application-configured set of save slots through `SaveManagementService` while retaining V1 unchanged.

## Architecture

- `Models/` — gameplay data, slot configuration, metadata, and immutable result models.
- `Abstractions/` — serializer, storage, and storage-factory contracts.
- `Serialization/` — strict `System.Text.Json` serialization.
- `Storage/` — bounded, temporary-file-backed local storage.
- `Services/` — validation, V1 `SaveService`, and V2 `SaveManagementService`.

`SaveService` coordinates exactly one `ISaveStorage`. `SaveManagementService` derives per-slot paths, coordinates gameplay and metadata storage, and does not put engine-specific data into the library.

## V2 setup and lifecycle

```csharp
var manager = new SaveManagementService(
    new SaveSlotConfiguration("Saves", slotCount: 3),
    new JsonSaveSerializer(),
    new FileSaveStorageFactory(),
    TimeProvider.System);

SaveInitializationResult initialized = await manager.InitializeAsync();
if (!initialized.IsSuccess)
    throw initialized.Diagnostic!;

IReadOnlyList<SaveSlotInfo> slots = await manager.GetAllSlotsAsync();
```

`SlotCount` is fixed for a manager and must be greater than zero. Indices are zero-based: `0` through `SlotCount - 1`. `IsInitialized` becomes `true` only after successful initialization.

Initialization is mandatory before save, load, delete, occupancy, or slot-info operations. Before initialization these operations throw `InvalidOperationException`; after successful initialization invalid indices throw `ArgumentOutOfRangeException` before storage or lock access.

Initialization creates the root directory and its `Metadata` child directory, but never creates empty slot files. A failed initialization leaves the manager uninitialized so a later `InitializeAsync` can retry. Concurrent calls share one initialization operation; cancelling one caller only cancels that caller's wait, not the shared initialization.

Increasing a slot count in a later manager exposes new logical slots. Reducing it merely makes higher indices inaccessible; their gameplay and metadata files are left untouched and can be reached again by a later larger configuration.

## Slot format and occupancy

```text
Saves/
├── slot_0.json       # gameplay
├── slot_1.json
└── Metadata/
    ├── slot_0.json   # system metadata
    └── slot_1.json
```

Gameplay-file existence alone determines occupancy. A corrupted gameplay file is still occupied. Metadata can never make a slot occupied.

`GetAllSlotsAsync` returns every configured slot in ascending index order without deserializing gameplay. Each immutable `SaveSlotInfo` exposes `SlotIndex`, `IsOccupied`, `MetadataAvailable`, nullable `CreatedAt`, `LastSavedAt`, `SaveVersion`, and optional `Diagnostic`. Metadata fields are populated only when metadata is read and validated successfully. A valid orphaned metadata file is shown as available with an inconsistency diagnostic, while the slot remains empty.

Metadata contains only:

- `SlotIndex`
- UTC `CreatedAt`
- UTC `LastSavedAt`
- gameplay `SaveVersion`

`SaveVersion` remains the V1 gameplay-format version (currently `1`); it is not a metadata-format version. Future gameplay schema changes must increment it and add an explicit migration strategy rather than silently accepting older data.

## Saving, loading, and deleting

```csharp
SaveSlotSaveResult saved = await manager.SaveAsync(0, gameSaveData, allowOverwrite: false);
if (saved.Status == SaveSlotSaveStatus.OverwriteRequired)
{
    // Request explicit overwrite permission from the game or player.
}

SaveSlotLoadResult loaded = await manager.LoadAsync(0);
if (loaded.Status == SaveSlotLoadStatus.Loaded)
{
    GameSaveData data = loaded.SaveData!;
}
```

Saving an occupied slot requires `allowOverwrite: true`. Gameplay commits first, metadata second. Overwrites preserve a valid existing `CreatedAt` and update `LastSavedAt` using the injected `TimeProvider` as a UTC `DateTimeOffset`.

If existing metadata is missing or corrupted, an overwrite still commits the new gameplay but does not fabricate a new `CreatedAt` or metadata file. It returns `SavedWithMetadataUnavailable` and retains a diagnostic. Likewise, a metadata write failure after gameplay commit returns that partial-success status; the gameplay save remains usable.

Loading an empty slot returns `Empty`. Invalid gameplay returns `Corrupted` and leaves its file intact. Missing/corrupt metadata does not prevent valid gameplay loading. Delete is idempotent: it deletes gameplay then metadata. If metadata cleanup fails after gameplay deletion, the result reports incomplete cleanup; a later delete retries metadata cleanup.

Expected outcomes use result statuses (`Empty`, `OverwriteRequired`, `Corrupted`, metadata-unavailable and incomplete-cleanup states). Unexpected gameplay infrastructure failures, such as filesystem access errors, propagate instead of being hidden.

## Validation and JSON policy

JSON is human-readable and strict: malformed JSON, unknown properties, and missing required properties are rejected. Invalid persisted gameplay is reported as `InvalidDataException` by the V1 layer and as a corrupted-slot result by V2 loading.

Gameplay validation requires:

- current save version `1`;
- a player and enemy collection with unique, non-empty enemy identifiers;
- one explicit valid position discriminator per entity;
- exactly one matching 2D or 3D coordinate object; and
- finite coordinates (no `NaN` or infinity).

Health and score are intentionally not restricted by arbitrary game rules.

## File safety, limits, cancellation, and synchronization

`FileSaveStorage` defaults to a 10 MiB maximum read size and checks the file length before reading the entire file. Configure a different positive byte limit with `new FileSaveStorageFactory(maximumSaveFileSizeBytes)`.

Writes use a unique temporary file in the destination directory. The temporary file is flushed and closed before `File.Replace` or `File.Move` commits it, so a temporary-write or replacement failure preserves the existing destination where the filesystem supports those operations. Gameplay and metadata are independent commits, not a transaction.

Cancellation is cooperative during preparation and before the storage commit point. Cancellation before gameplay commit propagates and does not replace the gameplay save. Once gameplay has committed, cancellation or failure while writing metadata produces the documented partial-success result and cannot roll gameplay back.

Every V2 slot operation (including initialization cleanup, save, load, delete, occupancy, and slot information) uses a static per-slot lock keyed by normalized root path. Separate slots can progress independently; managers in the same process that use the same normalized root coordinate on the same slot. Cross-process locking and coordination through filesystem aliases/symlinks are outside V2.

## Platform and recovery limitations

The supplied root path is trusted application input. Filesystem permissions, sharing behavior, and replacement atomicity vary by operating system and filesystem. Process crashes can leave uniquely named temporary files. V2 deliberately does not perform stale-temp recovery, automatic metadata repair, migration, backup, or cross-process locking.

## Deferred from V2

Cloud storage, encryption, compression, backups, autosave, multiple slot groups, save migration, metadata repair, stale-temp recovery, cross-process locks, and engine adapters are intentionally deferred.
