public class ChatMessageRecord
{
    public string role { get; set; } = default!;   // "user" | "assistant"
    public string text { get; set; } = default!;
}

public class ChatSessionRecord
{
    public string sessionId { get; set; } = default!;
    public string startedAt { get; set; } = default!;   // ISO 8601
    public string? endedAt { get; set; }                // null if incomplete
    public List<ChatMessageRecord> messages { get; set; } = new();
}

public class NpcChatHistoryDoc
{
    public string id { get; set; } = default!;          // "{userId}_{npcId}_history"
    public string userId { get; set; } = default!;
    public string npcId { get; set; } = default!;
    public List<ChatSessionRecord> sessions { get; set; } = new();
}
