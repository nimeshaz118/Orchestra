namespace Orchestra.Api.Modules.Conversations;

public sealed record CreateConversationRequest(string? Title);
public sealed record PatchConversationRequest(string? Title, bool? IsArchived, int Version);
public sealed record SendMessageRequest(string? Content);
public sealed record ConversationDto(Guid ConversationId, string Title, string Status,
    bool IsArchived, DateTime CreatedAt, DateTime UpdatedAt, int Version);
public sealed record ConversationDetailDto(Guid ConversationId, string Title, string Status,
    bool IsArchived, DateTime CreatedAt, DateTime UpdatedAt,
    DateTime? LastMessageAt, int MessageCount, int Version);
public sealed record ConversationListItemDto(Guid ConversationId, string Title,
    DateTime CreatedAt, DateTime UpdatedAt, string? LastMessagePreview, bool IsArchived);
public sealed record PageDto<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);
public sealed record MessageModelDto(Guid ModelId, string DisplayName);
public sealed record MessageDto(Guid MessageId, string Role, string Content, string Status,
    DateTime CreatedAt, MessageModelDto? Model, Guid? RequestId);
public sealed record MessagePageDto(IReadOnlyList<MessageDto> Items, string? NextCursor);
public sealed record ChatInputMessage(string Role, string Content);
public sealed record ChatModelCandidate(Guid ModelId, Guid ProviderId, string DisplayName,
    Guid PricingId, decimal InputCostPerMillionTokens, decimal OutputCostPerMillionTokens,
    Guid RoutingPolicyId, string RoutingReason, int ContextLimit);
public sealed record ChatDispatch(Guid UserId, Guid ConversationId, Guid CorrelationId,
    Guid? DepartmentId, string Prompt, IReadOnlyList<ChatInputMessage> History,
    IReadOnlyList<ChatModelCandidate> Candidates, int MaxInputTokens, int MaxOutputTokens);
public sealed record PreparedChat(Guid RequestId, ChatDispatch? Dispatch, MessageModelDto? ReplayedModel = null);
public sealed record ReconcileChatUsageRequest(bool ConfirmedNoCharge,
    int? InputTokens, int? OutputTokens, string? ProviderRequestId, string? Note);
public sealed record ChatUsageReconciliationResult(Guid RequestId, Guid RoutingAttemptId,
    decimal CreditsCharged, decimal CreditsReleased, decimal AvailableCredits,
    decimal ReservedCredits, DateTime ReconciledAt);
