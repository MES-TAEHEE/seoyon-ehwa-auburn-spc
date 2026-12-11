namespace SEau.Spc.Contracts;

public static class AlarmRules
{
    public const string OutOfControl = "OUT_OF_CONTROL";
    public const string OutOfSpec = "OUT_OF_SPEC";
    public const string RunRule = "RUN_RULE";
    public const string DefectSurge = "DEFECT_SURGE";
    public const string CpkBelow = "CPK_BELOW";
    public const string DefectRate = "DEFECT_RATE";
    public const string InterfaceFail = "INTERFACE_FAIL";
}

public static class AlarmStatuses
{
    public const string Open = "OPEN";
    public const string Ack = "ACK";
    public const string Closed = "CLOSED";
}

public sealed record AlarmSummaryDto(
    long AlarmId,
    Guid AlarmGuid,
    string RuleCode,
    string RuleName,
    string Severity,
    string Status,
    DateTimeOffset OccurredAt,
    string? LineCode,
    string? MachineCode,
    string? PartNo,
    string? CtqCode,
    string? DefectCode,
    long? InspectionId,
    decimal? ObservedValue,
    decimal? LimitValue,
    string Message,
    string? AssigneeName);

public sealed record AlarmNoteDto(long AlarmNoteId, string NoteText, string CreatedByName, DateTimeOffset CreatedAt);

public sealed record NotificationDto(long NotificationId, string Channel, string Target, string Status, int Attempts, DateTimeOffset? SentAt, string? LastError);

public sealed record AlarmDetailDto(
    AlarmSummaryDto Alarm,
    int? MachineId,
    int? PartId,
    int? CtqId,
    int? CavityNo,
    string? AckByName,
    DateTimeOffset? AckAt,
    string? ClosedByName,
    DateTimeOffset? ClosedAt,
    IReadOnlyList<AlarmNoteDto> Notes,
    IReadOnlyList<NotificationDto> Notifications);

public sealed record AlarmAckRequest(int? AssigneeUserId, string? Note);

public sealed record AlarmCloseRequest(string Note);

public sealed record AlarmNoteRequest(string Note);
