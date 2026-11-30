using EngineIndependentSaveSystem.Abstractions;

namespace EngineIndependentSaveSystem.Storage;

public sealed class FileSaveStorageFactory(long maximumSaveFileSizeBytes = FileSaveStorage.DefaultMaximumSaveFileSizeBytes) : ISaveStorageFactory
{
    public ISaveStorage Create(string saveFilePath) => new FileSaveStorage(saveFilePath, maximumSaveFileSizeBytes);
}
