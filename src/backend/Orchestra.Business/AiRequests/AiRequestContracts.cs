namespace Orchestra.Api.Modules.AiRequests;

public sealed record AiRequestDto(Guid RequestId, Guid ConversationId, string State,
    DateTime? StartedAt, DateTime? CompletedAt, Guid? AssistantMessageId, string? SafeErrorCode);

public sealed record CancelAiRequestDto(Guid RequestId, string State, bool PartialOutputSaved,
    decimal CreditsReleased, decimal CreditsSettled);

public sealed record InternalCancelDto(string State, bool? ProviderStarted);
