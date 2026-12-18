namespace Solovix.Core.Models;

public enum QueuePolicy
{
    StrictFifo = 0,
    LoadedModelPriority = 1,
    EngineAffinity = 2,
    SmallestModelFirst = 3
}

public enum MemoryEvictionPolicy
{
    FullUnload = 0,
    ParkToRam = 1
}

public enum UnknownModelSizePolicy
{
    UseEstimate = 0,
    BlockConservatively = 1
}

public enum EngineStartMode
{
    Process = 0,
    WindowsService = 1
}

public enum ModelResidency
{
    Unloaded = 0,
    Vram = 1,
    RamParked = 2
}

public enum AppThemeMode
{
    System = 0,
    Dark = 1,
    Light = 2
}
