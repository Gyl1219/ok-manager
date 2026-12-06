using Avalonia.Controls;
using ScriptManager.App.ViewModels;
using ScriptManager.Core.Localization;

namespace ScriptManager.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel vm)
            {
                vm.ShowInstallDialogHandler = ShowInstallDialogAsync;
                vm.ShowAlertHandler = (title, message) =>
                    new ConfirmWindow(title, message, Loc.Get("Common_Ok"), showCancel: false).ShowDialog<bool>(this);
                vm.ShowConfirmHandler = (title, message, confirmText) =>
                    new ConfirmWindow(title, message, confirmText, showCancel: true).ShowDialog<bool>(this);
                vm.ShowPowerCountdownHandler = PowerCountdownWindow.ShowFor;
            }
        };
    }

    private int _openInstallDialogs;

    /// <summary>
    /// Shows the install progress window and completes when it closes. It is not a modal dialog:
    /// a modal dialog disables the whole main window, so it could not be moved or minimized while a
    /// large package downloads. Only the main window's content is disabled instead.
    /// </summary>
    private Task ShowInstallDialogAsync(InstallDialogViewModel dialog)
    {
        var closed = new TaskCompletionSource();
        var window = new InstallProgressWindow(dialog);
        window.Closed += (_, _) =>
        {
            if (--_openInstallDialogs == 0 && Content is Control content)
                content.IsEnabled = true;
            closed.TrySetResult();
        };

        if (_openInstallDialogs++ == 0 && Content is Control root)
            root.IsEnabled = false;
        window.Show(this);
        return closed.Task;
    }
}
