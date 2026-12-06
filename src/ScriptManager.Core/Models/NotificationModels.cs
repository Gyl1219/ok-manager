using System.Text.Json.Serialization;

namespace ScriptManager.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NotificationChannelType
{
    System,
    Smtp,
    ServerChan,
    PushPlus,
    WeCom,
    DingTalk,
    Feishu,
    Bark,
    Discord,
    CustomWebhook
}

/// <summary>When a finished run is pushed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NotificationTrigger
{
    /// <summary>Every finished run.</summary>
    Always,

    /// <summary>Only runs where something failed or a problem was found.</summary>
    ProblemsOnly,

    /// <summary>Only runs where something failed.</summary>
    FailuresOnly
}

/// <summary>
/// One configured push target. A flat bag of fields: each channel type uses only the ones it needs.
/// Stored in the local, git-ignored state.json, so keys and passwords stay on this PC.
/// </summary>
public sealed class NotificationChannelConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public NotificationChannelType Type { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    /// <summary>Webhook URL (WeCom, DingTalk, Feishu, Discord, custom) or Bark server.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Server酱 SendKey, PushPlus token, Bark device key.</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>Signing secret of a DingTalk or Feishu robot (optional).</summary>
    public string Secret { get; set; } = string.Empty;

    /// <summary>PushPlus group topic (optional).</summary>
    public string Topic { get; set; } = string.Empty;

    public string SmtpHost { get; set; } = string.Empty;
    public int SmtpPort { get; set; } = 465;
    public string SmtpUser { get; set; } = string.Empty;

    /// <summary>SMTP password or authorization code (QQ/163 mail use an authorization code).</summary>
    public string SmtpPassword { get; set; } = string.Empty;

    /// <summary>Recipients, separated by commas or semicolons. Empty sends to <see cref="SmtpUser"/>.</summary>
    public string SmtpTo { get; set; } = string.Empty;

    /// <summary>Custom webhook HTTP method: POST or GET.</summary>
    public string Method { get; set; } = "POST";

    /// <summary>Custom webhook extra headers as a JSON object.</summary>
    public string Headers { get; set; } = string.Empty;

    /// <summary>Custom webhook body template; {title}, {content}, {markdown}, {html}, {outcome}, {datetime} are replaced.</summary>
    public string Template { get; set; } = string.Empty;

    public NotificationChannelConfig Clone() => (NotificationChannelConfig)MemberwiseClone();
}

public sealed class NotificationSettings
{
    public NotificationTrigger Trigger { get; set; } = NotificationTrigger.Always;

    /// <summary>Push after a queue run finishes.</summary>
    public bool NotifyQueueRuns { get; set; } = true;

    /// <summary>Push after a single project started by hand finishes.</summary>
    public bool NotifySingleRuns { get; set; }

    /// <summary>Send each run's report.html (with screenshots) on channels that take files or HTML.</summary>
    public bool SendDetailedReport { get; set; } = true;

    public List<NotificationChannelConfig> Channels { get; set; } = new();

    public NotificationSettings Clone() => new()
    {
        Trigger = Trigger,
        NotifyQueueRuns = NotifyQueueRuns,
        NotifySingleRuns = NotifySingleRuns,
        SendDetailedReport = SendDetailedReport,
        Channels = Channels.Select(c => c.Clone()).ToList()
    };
}
