using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.Conversations;

public sealed class ConversationsService(OrchestraDbContext db)
{
    public static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Title(string? value) => value is null ? "New conversation"
        : value.Trim() is { Length: >= 1 and <= 120 } clean ? clean
        : throw new ApiException(400, "VALIDATION_ERROR", "Title must contain 1–120 characters.");

    private static ConversationDto Dto(Conversation x) =>
        new(x.ConversationId, x.Title ?? "New conversation", "active",
            x.IsArchived, x.CreatedAt, x.UpdatedAt, x.Version);

    public async Task<Conversation> OwnedAsync(Guid userId, Guid id, CancellationToken ct) =>
        await db.Conversations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.ConversationId == id && x.UserId == userId && x.DeletedAt == null, ct)
        ?? throw new ApiException(404, "CONVERSATION_NOT_FOUND", "Conversation not found.");

    public async Task<ConversationDto> CreateAsync(Guid userId, CreateConversationRequest request,
        string? key, CancellationToken ct)
    {
        var title = Title(request.Title);
        if (key is not null && (key.Length is < 1 or > 150 || string.IsNullOrWhiteSpace(key)))
            throw new ApiException(400, "VALIDATION_ERROR", "Invalid Idempotency-Key.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (key is not null)
        {
            var lockKey = userId + ":" + key;
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
            var prior = await db.ConversationCreateKeys.AsNoTracking().SingleOrDefaultAsync(
                x => x.UserId == userId && x.IdempotencyKey == key, ct);
            if (prior is not null)
            {
                if (prior.PayloadHash != Hash(title))
                    throw new ApiException(409, "IDEMPOTENCY_CONFLICT", "This key was used with a different title.");
                var previous = await db.Conversations.AsNoTracking()
                    .SingleAsync(x => x.ConversationId == prior.ConversationId, ct);
                await tx.CommitAsync(ct);
                return Dto(previous);
            }
        }

        var departmentId = await db.AppUsers.AsNoTracking()
            .Where(x => x.UserId == userId).Select(x => x.DepartmentId).SingleAsync(ct);
        var now = DateTime.UtcNow;
        var row = new Conversation
        {
            ConversationId = Guid.NewGuid(), UserId = userId, DepartmentId = departmentId,
            Title = title, IsArchived = false, Version = 1, CreatedAt = now, UpdatedAt = now
        };
        db.Conversations.Add(row);
        await db.SaveChangesAsync(ct);
        if (key is not null)
            db.ConversationCreateKeys.Add(new ConversationCreateKey
            {
                UserId = userId, IdempotencyKey = key,
                PayloadHash = Hash(title), ConversationId = row.ConversationId
            });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(row);
    }

    public async Task<PageDto<ConversationListItemDto>> ListAsync(Guid userId, string? q,
        bool archived, int page, int pageSize, string? sort, CancellationToken ct)
    {
        if (page < 1 || pageSize is < 1 or > 100 || page > int.MaxValue / pageSize)
            throw new ApiException(400, "INVALID_PAGINATION", "Invalid page or pageSize.");
        if (q?.Length > 100 || sort is not null and not ("updated_desc" or "updated_asc"))
            throw new ApiException(400, "INVALID_FILTER", "Invalid conversation filter.");

        var query = db.Conversations.AsNoTracking().Where(x =>
            x.UserId == userId && x.DeletedAt == null && x.IsArchived == archived);
        if (!string.IsNullOrWhiteSpace(q))
            query = query.Where(x => EF.Functions.ILike(x.Title!, "%" + q.Trim() + "%"));
        var count = await query.CountAsync(ct);
        query = sort == "updated_asc"
            ? query.OrderBy(x => x.UpdatedAt).ThenBy(x => x.ConversationId)
            : query.OrderByDescending(x => x.UpdatedAt).ThenByDescending(x => x.ConversationId);

        var rows = await query.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new
            {
                Conversation = x,
                Preview = db.ConversationMessages.Where(m =>
                    m.ConversationId == x.ConversationId && m.DeletedAt == null)
                    .OrderByDescending(m => m.SequenceId).Select(m => m.Content).FirstOrDefault()
            }).ToListAsync(ct);
        var items = rows.Select(x => new ConversationListItemDto(
            x.Conversation.ConversationId, x.Conversation.Title ?? "New conversation",
            x.Conversation.CreatedAt, x.Conversation.UpdatedAt,
            x.Preview is { Length: > 120 } ? x.Preview[..120] : x.Preview,
            x.Conversation.IsArchived)).ToList();
        return new PageDto<ConversationListItemDto>(items, page, pageSize, count);
    }

    public async Task<ConversationDetailDto> GetAsync(Guid userId, Guid id, CancellationToken ct)
    {
        var row = await OwnedAsync(userId, id, ct);
        var messages = db.ConversationMessages.AsNoTracking()
            .Where(x => x.ConversationId == id && x.DeletedAt == null);
        return new ConversationDetailDto(id, row.Title ?? "New conversation", "active",
            row.IsArchived, row.CreatedAt, row.UpdatedAt,
            await messages.MaxAsync(x => (DateTime?)x.CreatedAt, ct),
            await messages.CountAsync(ct), row.Version);
    }

    public async Task<ConversationDto> PatchAsync(Guid userId, Guid id,
        PatchConversationRequest request, CancellationToken ct)
    {
        if (request.Version < 1 || (request.Title is null && request.IsArchived is null))
            throw new ApiException(400, "VALIDATION_ERROR", "Supply version and at least one field.");
        var title = request.Title is null ? null : Title(request.Title);
        var archived = request.IsArchived;
        var changed = await db.Conversations.Where(x =>
            x.ConversationId == id && x.UserId == userId && x.DeletedAt == null &&
            x.Version == request.Version).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.Title, x => title ?? x.Title)
            .SetProperty(x => x.IsArchived, x => archived ?? x.IsArchived)
            .SetProperty(x => x.Version, x => x.Version + 1)
            .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), ct);
        if (changed == 0)
        {
            await OwnedAsync(userId, id, ct);
            throw new ApiException(409, "VERSION_CONFLICT", "Reload and use the latest version.");
        }
        return Dto(await OwnedAsync(userId, id, ct));
    }

    public async Task DeleteAsync(Guid userId, Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.conversation WHERE conversation_id = {id} FOR UPDATE", ct);
        var row = await db.Conversations.SingleOrDefaultAsync(x =>
            x.ConversationId == id && x.UserId == userId, ct)
            ?? throw new ApiException(404, "CONVERSATION_NOT_FOUND", "Conversation not found.");
        if (row.DeletedAt is null)
        {
            var running = await db.AiRequests.AnyAsync(x =>
                x.ConversationId == id && (x.Status == "QUEUED" || x.Status == "PROCESSING"), ct);
            if (running)
                throw new ApiException(409, "REQUEST_IN_PROGRESS", "Wait for the current request.");
            var now = DateTime.UtcNow;
            row.DeletedAt = now;
            row.Version++;
            await db.ConversationMessages.Where(x =>
                x.ConversationId == id && x.DeletedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedAt, now), ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<MessagePageDto> MessagesAsync(Guid userId, Guid id,
        string? before, int limit, CancellationToken ct)
    {
        await OwnedAsync(userId, id, ct);
        if (limit is < 1 or > 100)
            throw new ApiException(400, "INVALID_LIMIT", "Limit must be 1–100.");
        long? sequence = null;
        if (before is not null)
        {
            try
            {
                if (before.Length > 16) throw new FormatException();
                var bytes = Convert.FromBase64String(before);
                if (bytes.Length != 8) throw new FormatException();
                sequence = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(bytes);
                if (sequence <= 0) throw new FormatException();
            }
            catch (FormatException)
            {
                throw new ApiException(400, "INVALID_CURSOR", "Invalid message cursor.");
            }
        }

        var query = db.ConversationMessages.AsNoTracking()
            .Where(x => x.ConversationId == id && x.DeletedAt == null);
        if (sequence.HasValue) query = query.Where(x => x.SequenceId < sequence);
        var rows = await query.OrderByDescending(x => x.SequenceId)
            .Take(limit + 1).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var ids = page.Where(x => x.ModelId.HasValue).Select(x => x.ModelId!.Value).Distinct().ToArray();
        var names = await db.AiModels.AsNoTracking().Where(x => ids.Contains(x.ModelId))
            .ToDictionaryAsync(x => x.ModelId, x => x.DisplayName, ct);
        var items = page.Select(x => new MessageDto(x.MessageId, x.Role.ToLowerInvariant(),
            x.Content, x.Status.ToLowerInvariant(), x.CreatedAt,
            x.ModelId is Guid modelId && names.TryGetValue(modelId, out var name)
                ? new MessageModelDto(modelId, name) : null, x.RequestId)).ToList();
        string? cursor = null;
        if (rows.Count > limit)
        {
            var bytes = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes, page[^1].SequenceId);
            cursor = Convert.ToBase64String(bytes);
        }
        return new MessagePageDto(items, cursor);
    }
}
