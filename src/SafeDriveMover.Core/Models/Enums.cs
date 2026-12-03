namespace SafeDriveMover.Core.Models;

public enum SafetyLevel
{
    Safe = 0,
    Caution = 1,
    Blocked = 2
}

public enum ItemKind
{
    Program,
    Game,
    DevCache,
    UserFolder,
    LargeFile,
    CustomFolder
}

public enum LinkKind
{
    DirectoryJunction,
    FileSymlink
}

public enum HealthStatus
{
    Healthy,
    LinkMissing,
    TargetMissing,
    TargetDriveUnmounted,
    NotALink,
    Error
}

public enum TransactionState
{
    Pending,
    Copying,
    Verifying,
    Swapping,
    CleaningBackup,
    Completed,
    RolledBack,
    Failed
}

public enum TransactionDirection
{
    MoveOffC,
    RestoreToC
}
