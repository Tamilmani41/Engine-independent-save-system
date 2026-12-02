namespace EngineIndependentSaveSystem.Models;

public sealed class SaveSlotConfiguration
{
    public SaveSlotConfiguration(string rootDirectory, int slotCount)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory)) throw new ArgumentException("A root save directory is required.", nameof(rootDirectory));
        if (slotCount <= 0) throw new ArgumentOutOfRangeException(nameof(slotCount), "Slot count must be greater than zero.");
        RootDirectory = rootDirectory;
        SlotCount = slotCount;
    }

    public string RootDirectory { get; }
    public int SlotCount { get; }
}
