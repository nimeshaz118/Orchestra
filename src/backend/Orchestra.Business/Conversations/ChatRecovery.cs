using Microsoft.EntityFrameworkCore;

namespace Orchestra.Api.Modules.Conversations;

public sealed partial class ChatCredits
{
    // Operator command. A claimed grant can never be treated as proof of no charge.
    private sealed record Abandoned(Guid RequestId, Guid AttemptId, bool Claimed);

    public async Task RecoverAbandonedAsync(CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<Abandoned>($"""
            SELECT a.request_id AS "RequestId", a.routing_attempt_id AS "AttemptId",
                g.claimed_at IS NOT NULL AS "Claimed"
            FROM ai_orchestration.request_routing_attempt a
            JOIN ai_orchestration.ai_request r ON r.request_id = a.request_id
            JOIN ai_orchestration.chat_execution_grant g ON g.routing_attempt_id = a.routing_attempt_id
            WHERE r.status = 'PROCESSING' AND a.status IN ('SELECTED','SENT')
              AND ((g.claimed_at IS NULL AND g.expires_at <= statement_timestamp())
                OR g.claimed_at < statement_timestamp() - interval '15 minutes')
            ORDER BY g.expires_at
            """).ToListAsync(ct);
        foreach (var row in rows)
        {
            // Each operation rechecks the current attempt under the same request lock as grant redemption.
            if (row.Claimed)
                await MarkForReconciliationAsync(row.RequestId, "", ct, row.AttemptId);
            else
                await FinishBeforeProviderAsync(row.RequestId, true, "EXPIRED_BEFORE_DISPATCH", ct, row.AttemptId);
        }
    }
}
