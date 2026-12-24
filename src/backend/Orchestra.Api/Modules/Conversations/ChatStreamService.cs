using System.Text.Json;

namespace Orchestra.Api.Modules.Conversations;

public sealed class ChatStreamService(ChatExecutionService execution)
{
    public async Task JsonAsync(PreparedChat chat, HttpResponse response, CancellationToken disconnected)
    {
        var text = new System.Text.StringBuilder();
        object? model = null, outcome = null;
        var status = "error";
        await execution.StreamAsync(chat, (name, value, _) =>
        {
            if (name == "model") model = value;
            if (name == "token")
                text.Append(JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web).GetProperty("text").GetString());
            if (name is "completed" or "cancelled" or "error") (status, outcome) = (name, value);
            return Task.CompletedTask;
        }, disconnected);
        response.Headers.CacheControl = "no-store";
        if (status == "error") response.StatusCode = 502;
        await response.WriteAsJsonAsync(new { chat.RequestId, model, answer = text.ToString(), status, outcome },
            cancellationToken: disconnected);
    }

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
