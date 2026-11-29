namespace SData.Ingest;

// JSON property names and order are shared with persisted MQ history.
internal readonly record struct MqConsumptionDiagnostics(
    string Stage,
    DateTimeOffset? StageSince,
    int PendingPersistence,
    int PendingConfirmation,
    DateTimeOffset? LastProgressAt,
    IReadOnlyList<MqFailureItem> Failures,
    int BlockedMessages,
    DateTimeOffset? BlockedSince);
