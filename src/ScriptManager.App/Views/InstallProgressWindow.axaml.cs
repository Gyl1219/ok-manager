using Avalonia.Controls;
using ScriptManager.App.ViewModels;

namespace ScriptManager.App.Views;

/// <summary>Window shown while a project downloads and installs; the main window's content is disabled meanwhile.</summary>
public partial class InstallProgressWindow : Window
{
    private bool _closeRequested;

    public InstallProgressWindow()
    {
        InitializeComponent();
    }

    public InstallProgressWindow(InstallDialogViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.CloseRequested += () =>
        {
            _closeRequested = true;
            Close();
        };

        // Closing with the title-bar X while running cancels the install.
        Closing += (_, _) =>
        {
            if (!_closeRequested && viewModel.IsRunning)
            {
                viewModel.Cancel();
            }
        };
    }
}
