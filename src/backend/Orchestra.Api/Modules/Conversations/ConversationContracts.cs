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
public sealed record SelectedProvider(Guid ModelId, string DisplayName, string ModelKey,
    string BaseUrl, string? CredentialReference, int TimeoutSeconds);
public sealed record PreparedChat(Guid RequestId, Guid ConversationId, bool Replay,
    string Status, SelectedProvider? Provider, IReadOnlyList<ChatInputMessage>? Messages,
    int MaxOutputTokens);
