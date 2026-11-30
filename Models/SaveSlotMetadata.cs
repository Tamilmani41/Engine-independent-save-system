using System.Text.Json.Serialization;

namespace EngineIndependentSaveSystem.Models;

public sealed class SaveSlotMetadata
{
    [JsonRequired] public int SlotIndex { get; init; }
    [JsonRequired] public DateTimeOffset CreatedAt { get; init; }
    [JsonRequired] public DateTimeOffset LastSavedAt { get; init; }
    [JsonRequired] public int SaveVersion { get; init; }
}
