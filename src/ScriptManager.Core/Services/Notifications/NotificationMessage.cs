namespace ScriptManager.Core.Services.Notifications;

/// <summary>A file sent along with a notification (a run report with its screenshots inlined).</summary>
public sealed record NotificationAttachment(string FileName, string MediaType, byte[] Content);

/// <summary>
/// One notification in every form a channel may want; each channel picks the richest one it can show.
/// </summary>
public sealed class NotificationMessage
{
    public required string Title { get; init; }

    /// <summary>Plain text body.</summary>
    public required string Text { get; init; }

    /// <summary>Markdown body (Server酱, WeCom, DingTalk, Feishu, Discord).</summary>
    public required string Markdown { get; init; }

    /// <summary>Self-contained HTML summary (mail body, PushPlus).</summary>
    public required string Html { get; init; }

    /// <summary>One line for compact targets such as the Windows notification.</summary>
    public required string Short { get; init; }

    /// <summary>Outcome key: Succeeded, PartialFailed, Failed, Cancelled or Test.</summary>
    public string Outcome { get; init; } = "Succeeded";

    public bool IsFailure => Outcome is "Failed" or "PartialFailed";

    /// <summary>Detailed run reports; only sent when the user enabled detailed reports.</summary>
    public IReadOnlyList<NotificationAttachment> Attachments { get; init; } = Array.Empty<NotificationAttachment>();
}
