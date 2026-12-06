using System.Drawing;
using System.Windows.Forms;

namespace ScriptManager.Win32;

/// <summary>
/// Shows a Windows notification through a short-lived notification-area icon. Windows 10/11 present
/// the balloon as a toast, and it works for an unpackaged app without registering an AppUserModelID.
/// </summary>
public static class SystemToastService
{
    private const int TitleLimit = 63;
    private const int TextLimit = 255;
    private static readonly TimeSpan IconLifetime = TimeSpan.FromSeconds(15);

    public static Task ShowAsync(string title, string message)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var icon = LoadAppIcon();
                using var notifyIcon = new NotifyIcon
                {
                    Icon = icon,
                    Text = Clip(title, 63),
                    Visible = true
                };
                notifyIcon.ShowBalloonTip(
                    (int)IconLifetime.TotalMilliseconds,
                    Clip(title, TitleLimit),
                    Clip(string.IsNullOrWhiteSpace(message) ? " " : message, TextLimit),
                    ToolTipIcon.Info);
                tcs.TrySetResult();

                using var timer = new System.Windows.Forms.Timer { Interval = (int)IconLifetime.TotalMilliseconds };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    notifyIcon.Visible = false;
                    Application.ExitThread();
                };
                timer.Start();
                Application.Run();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "SystemToast"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && Icon.ExtractAssociatedIcon(exe) is { } icon)
                return icon;
        }
        catch
        {
            // Fall back to the stock icon.
        }
        return (Icon)SystemIcons.Information.Clone();
    }

    /// <summary>Clips to <paramref name="limit"/> UTF-16 units without splitting a surrogate pair.</summary>
    private static string Clip(string text, int limit)
    {
        if (text.Length <= limit) return text;
        var cut = limit - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut] + "…";
    }
}
