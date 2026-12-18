using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Data;

public partial class OrchestraDbContext
{
    public DbSet<ConversationCreateKey> ConversationCreateKeys => Set<ConversationCreateKey>();
    public DbSet<ConversationMessage> ConversationMessages => Set<ConversationMessage>();
    public DbSet<ModelSelectionPolicy> ModelSelectionPolicies => Set<ModelSelectionPolicy>();

    private static void ConfigureConversations(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Conversation>(entity =>
        {
            entity.Property(x => x.IsArchived).HasColumnName("is_archived");
            entity.Property(x => x.Version).HasColumnName("version");
        });
        modelBuilder.Entity<AiRequest>(entity =>
        {
            entity.Property(x => x.PromptHash).HasMaxLength(64).IsFixedLength().HasColumnName("prompt_hash");
            entity.Property(x => x.TaskCategory).HasMaxLength(30).HasColumnName("task_category");
            entity.Property(x => x.ChatSelectionPolicyId).HasColumnName("chat_selection_policy_id");
            entity.Property(x => x.ChatBudgetCapUsd)
                .HasPrecision(20, 8).HasColumnName("chat_budget_cap_usd");
            entity.Property(x => x.ChatCreditAccountId).HasColumnName("chat_credit_account_id");
            entity.Property(x => x.ChatPricingId).HasColumnName("chat_pricing_id");
            entity.Property(x => x.ChatReservedCredits).HasPrecision(20, 8).HasColumnName("chat_reserved_credits");
            entity.Property(x => x.ChatCreditsPerUsd).HasPrecision(20, 8).HasColumnName("chat_credits_per_usd");
        });
        modelBuilder.Entity<ModelSelectionPolicy>(entity =>
        {
            entity.ToTable("model_selection_policy", "ai_orchestration");
            entity.HasKey(x => x.PolicyId);
            entity.Property(x => x.PolicyId).HasColumnName("policy_id");
            entity.Property(x => x.DepartmentId).HasColumnName("department_id");
            entity.Property(x => x.PolicyName).HasMaxLength(150).HasColumnName("policy_name");
            entity.Property(x => x.CostWeight).HasPrecision(5, 4).HasColumnName("cost_weight");
            entity.Property(x => x.QualityWeight).HasPrecision(5, 4).HasColumnName("quality_weight");
            entity.Property(x => x.LatencyWeight).HasPrecision(5, 4).HasColumnName("latency_weight");
            entity.Property(x => x.MaximumCostPerRequest)
                .HasPrecision(20, 8).HasColumnName("maximum_cost_per_request");
            entity.Property(x => x.FallbackModelId).HasColumnName("fallback_model_id");
            entity.Property(x => x.Rules).HasColumnType("jsonb").HasColumnName("rules");
            entity.Property(x => x.IsActive).HasColumnName("is_active");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            entity.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            entity.Property(x => x.UpdatedByUserId).HasColumnName("updated_by_user_id");
            entity.Ignore(x => x.CreatedByUser);
            entity.Ignore(x => x.Department);
            entity.Ignore(x => x.FallbackModel);
            entity.Ignore(x => x.UpdatedByUser);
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
