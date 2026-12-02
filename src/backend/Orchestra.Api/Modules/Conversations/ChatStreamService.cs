using System.Text.Json;

namespace Orchestra.Api.Modules.Conversations;

public sealed class ChatStreamService(ChatExecutionService execution)
{
    public async Task StreamAsync(PreparedChat chat, HttpResponse response, CancellationToken disconnected)
    {
        response.StatusCode = 200;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";
        await execution.StreamAsync(chat,
            (name, value, ct) => EventAsync(response, name, value, ct), disconnected);
    }

    private static async Task EventAsync(HttpResponse response, string name,
        object value, CancellationToken ct)
    {
        await response.WriteAsync($"event: {name}\ndata: " +
            JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)) +
            "\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
}
