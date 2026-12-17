using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Data;

public partial class OrchestraDbContext
{
    public DbSet<ConversationCreateKey> ConversationCreateKeys => Set<ConversationCreateKey>();
    public DbSet<ConversationMessage> ConversationMessages => Set<ConversationMessage>();

    private static void ConfigureConversations(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Conversation>(entity =>
        {
            entity.Property(x => x.IsArchived).HasColumnName("is_archived");
            entity.Property(x => x.Version).HasColumnName("version");
        });
        modelBuilder.Entity<RequestRoutingAttempt>(entity =>
        {
            entity.Property(x => x.PolicyVersion).HasMaxLength(64).IsFixedLength().HasColumnName("policy_version");
            entity.Property(x => x.PricingId).HasColumnName("pricing_id");
            entity.Property(x => x.PricingVersion).HasColumnName("pricing_version");
            entity.Property(x => x.InputUsdPerMillion).HasPrecision(20, 8).HasColumnName("input_usd_per_million");
            entity.Property(x => x.OutputUsdPerMillion).HasPrecision(20, 8).HasColumnName("output_usd_per_million");
        });
        modelBuilder.Entity<AiRequest>(entity =>
        {
            entity.Property(x => x.PromptHash).HasMaxLength(64).IsFixedLength().HasColumnName("prompt_hash");
            entity.Property(x => x.ChatCreditAccountId).HasColumnName("chat_credit_account_id");
            entity.Property(x => x.ChatPricingId).HasColumnName("chat_pricing_id");
            entity.Property(x => x.ChatReservedCredits).HasPrecision(20, 8).HasColumnName("chat_reserved_credits");
            entity.Property(x => x.ChatCreditsPerUsd).HasPrecision(20, 8).HasColumnName("chat_credits_per_usd");
        });
        modelBuilder.Entity<ConversationCreateKey>(entity =>
        {
            entity.ToTable("conversation_create_key", "ai_orchestration");
            entity.HasKey(x => new { x.UserId, x.IdempotencyKey });
            entity.Property(x => x.UserId).HasColumnName("user_id");
            entity.Property(x => x.IdempotencyKey).HasMaxLength(150).HasColumnName("idempotency_key");
            entity.Property(x => x.PayloadHash).HasMaxLength(64).IsFixedLength().HasColumnName("payload_hash");
            entity.Property(x => x.ConversationId).HasColumnName("conversation_id");
        });
        modelBuilder.Entity<ConversationMessage>(entity =>
        {
            entity.ToTable("conversation_message", "ai_orchestration");
            entity.HasKey(x => x.MessageId);
            entity.Property(x => x.MessageId).HasColumnName("message_id").HasDefaultValueSql("gen_random_uuid()");
            entity.Property(x => x.SequenceId).HasColumnName("sequence_id").ValueGeneratedOnAdd();
            entity.Property(x => x.ConversationId).HasColumnName("conversation_id");
            entity.Property(x => x.RequestId).HasColumnName("request_id");
            entity.Property(x => x.ModelId).HasColumnName("model_id");
            entity.Property(x => x.Role).HasMaxLength(20).HasColumnName("role");
            entity.Property(x => x.Content).HasColumnName("content");
            entity.Property(x => x.Status).HasMaxLength(20).HasColumnName("status");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            entity.Property(x => x.DeletedAt).HasColumnName("deleted_at");
        });
    }
}
