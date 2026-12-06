using System.Globalization;
using System.Security;
using System.Security.Principal;
using System.Text;
using ScriptManager.Core.Services;

namespace ScriptManager.Win32;

/// <summary>
/// Wakes this PC from sleep or hibernation before scheduled queue runs, through a Windows Task Scheduler
/// task with "Wake the computer to run this task". The task starts OK-Manager with
/// <see cref="WakeArgument"/>: the new process exits at once if OK-Manager is already running, and
/// otherwise starts it so the scheduled run can happen.
/// </summary>
public sealed class WakeTaskService
{
    public const string TaskName = "OK-Manager-Wake";
    public const string WakeArgument = "--wake";

    /// <summary>Creates, replaces or (with no triggers) removes the wake task.</summary>
    public (bool Success, string? ErrorMessage) Sync(IReadOnlyList<WakeTrigger> triggers, string? executablePath = null)
    {
        try
        {
            if (triggers.Count == 0)
                return RemoveTask();

            var exe = executablePath ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                return (false, "Executable path not found.");

            var workingDir = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;
            var userId = WindowsIdentity.GetCurrent().Name;
            var xml = BuildTaskXml(userId, exe, WakeArgument, workingDir, triggers, DateTime.Today);

            var tempXml = Path.Combine(Path.GetTempPath(), $"ok-manager-wake-{Guid.NewGuid():N}.xml");
            try
            {
                File.WriteAllText(tempXml, xml, Encoding.Unicode);
                var (exitCode, output) = WindowsStartupService.RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXml}\" /F");
                return exitCode == 0
                    ? (true, null)
                    : (false, string.IsNullOrWhiteSpace(output) ? $"schtasks exited with code {exitCode}." : output.Trim());
            }
            finally
            {
                try { File.Delete(tempXml); } catch { }
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static string BuildTaskXml(
        string userId,
        string executablePath,
        string arguments,
        string workingDirectory,
        IReadOnlyList<WakeTrigger> triggers,
        DateTime startDate)
    {
        var escUser = SecurityElement.Escape(userId) ?? string.Empty;
        var escExe = SecurityElement.Escape(executablePath) ?? string.Empty;
        var escArgs = SecurityElement.Escape(arguments) ?? string.Empty;
        var escWorkDir = SecurityElement.Escape(workingDirectory) ?? string.Empty;

        var triggerXml = new StringBuilder();
        foreach (var trigger in triggers)
        {
            var start = (startDate.Date + trigger.TimeOfDay).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            var days = string.Concat(trigger.Days.Select(d => $"<{d} />"));
            triggerXml.Append($"""
                    <CalendarTrigger>
                      <StartBoundary>{start}</StartBoundary>
                      <Enabled>true</Enabled>
                      <ScheduleByWeek>
                        <DaysOfWeek>{days}</DaysOfWeek>
                        <WeeksInterval>1</WeeksInterval>
                      </ScheduleByWeek>
                    </CalendarTrigger>

                """);
        }

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Wakes this PC shortly before OK-Manager's scheduled queue runs.</Description>
              </RegistrationInfo>
              <Triggers>
            {triggerXml.ToString().TrimEnd()}
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{escUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <WakeToRun>true</WakeToRun>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escExe}</Command>
                  <Arguments>{escArgs}</Arguments>
                  <WorkingDirectory>{escWorkDir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static (bool Success, string? ErrorMessage) RemoveTask()
    {
        var (queryCode, _) = WindowsStartupService.RunSchtasks($"/Query /TN \"{TaskName}\"");
        if (queryCode != 0)
            return (true, null);

        var (exitCode, output) = WindowsStartupService.RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        return exitCode == 0
            ? (true, null)
            : (false, string.IsNullOrWhiteSpace(output) ? $"schtasks exited with code {exitCode}." : output.Trim());
    }
}
