namespace EngineIndependentSaveSystem.Abstractions;

/// <summary>Creates independent storage instances for manager-derived file paths.</summary>
public interface ISaveStorageFactory
{
    ISaveStorage Create(string saveFilePath);
}
