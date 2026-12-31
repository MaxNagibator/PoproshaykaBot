namespace PoproshaykaBot.Core.Diagnostics;

public enum MemorySampleStage
{
    Complete = 0,
    OwnProcess = 1,
    ProcessSnapshot = 2,
    ChildProcesses = 3,
    SystemCommit = 4,
}

public readonly record struct MemorySample(
    DateTimeOffset MeasuredAt,
    int ProcessId,
    int ProcessBits,
    long? PrivateBytes,
    long? AvailableCommitBytes,
    int? SystemProcessCount,
    int? ChildProcessCount,
    MemorySampleStage Stage);
