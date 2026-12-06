using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services.Notifications;

/// <summary>Sends finished runs to every enabled channel and logs what failed.</summary>
public sealed class NotificationService
{
    public const string LogScriptId = "notification";

    private readonly NotificationSender _sender;
    private readonly LogHubService? _logHub;
    private readonly Func<NotificationSettings> _settings;

    public NotificationService(NotificationSender sender, Func<NotificationSettings> settings, LogHubService? logHub = null)
    {
        _sender = sender;
        _settings = settings;
        _logHub = logHub;
    }

    /// <summary>Pushes a finished run when the settings ask for it. Never throws.</summary>
    public async Task NotifyRunAsync(RunHistoryEntry entry, CancellationToken ct = default)
    {
        try
        {
            var settings = _settings();
            var channels = settings.Channels.Where(c => c.Enabled).ToList();
            if (channels.Count == 0 || !NotificationComposer.ShouldNotify(settings, entry)) return;

            var includeReports = settings.SendDetailedReport;
            var message = await Task.Run(() => NotificationComposer.Compose(entry, includeReports), ct).ConfigureAwait(false);
            await Task.WhenAll(channels.Select(c => SendLoggedAsync(c, message, includeReports, ct))).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log(false, Loc.Format("Notify_SendFailedLog", "-", ex.Message));
        }
    }

    /// <summary>Sends a test message to one channel; returns the error, or null on success.</summary>
    public async Task<string?> SendTestAsync(NotificationChannelConfig channel, CancellationToken ct = default)
    {
        try
        {
            await _sender.SendAsync(channel, NotificationComposer.ComposeTest(), includeReports: false, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private async Task SendLoggedAsync(NotificationChannelConfig channel, NotificationMessage message, bool includeReports, CancellationToken ct)
    {
        var name = DisplayName(channel);
        try
        {
            await _sender.SendAsync(channel, message, includeReports, ct).ConfigureAwait(false);
            Log(true, Loc.Format("Notify_SentLog", name));
        }
        catch (Exception ex)
        {
            Log(false, Loc.Format("Notify_SendFailedLog", name, ex.Message));
        }
    }

    public static string DisplayName(NotificationChannelConfig channel) =>
        string.IsNullOrWhiteSpace(channel.Name) ? TypeName(channel.Type) : channel.Name;

    public static string TypeName(NotificationChannelType type) => Loc.Get("Notify_Type_" + type);

    private void Log(bool ok, string message)
    {
        if (_logHub is null) return;
        var source = Loc.Get("Nav_Notifications");
        if (ok) _logHub.LogInfo(LogScriptId, message, source);
        else _logHub.LogWarning(LogScriptId, message, source);
    }
}
