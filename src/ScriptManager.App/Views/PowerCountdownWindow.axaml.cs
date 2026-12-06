using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using ScriptManager.App.ViewModels;

namespace ScriptManager.App.Views;

/// <summary>
/// Always-on-top countdown before the post-queue power action, placed at the bottom right of the
/// screen so it is seen even when OK-Manager is minimized to the tray. Closes when the countdown ends.
/// </summary>
public partial class PowerCountdownWindow : Window
{
    private static PowerCountdownWindow? _current;
    private readonly PowerCountdownViewModel? _vm;

    public PowerCountdownWindow()
    {
        InitializeComponent();
    }

    public PowerCountdownWindow(PowerCountdownViewModel vm) : this()
    {
        _vm = vm;
        DataContext = vm;
        vm.PropertyChanged += OnVmPropertyChanged;
        Opened += (_, _) => PlaceBottomRight();
        Closed += (_, _) =>
        {
            vm.PropertyChanged -= OnVmPropertyChanged;
            if (ReferenceEquals(_current, this)) _current = null;
        };
    }

    /// <summary>Shows the countdown window, reusing the open one.</summary>
    public static void ShowFor(PowerCountdownViewModel vm)
    {
        if (_current is { } open)
        {
            open.Activate();
            return;
        }
        _current = new PowerCountdownWindow(vm);
        _current.Show();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PowerCountdownViewModel.IsActive) && _vm is { IsActive: false })
            Close();
    }

    private void PlaceBottomRight()
    {
        var screen = Screens.Primary ?? Screens.ScreenFromWindow(this);
        if (screen is null) return;
        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        var width = (int)(Bounds.Width * scale);
        var height = (int)(Bounds.Height * scale);
        var margin = (int)(16 * scale);
        Position = new PixelPoint(area.Right - width - margin, area.Bottom - height - margin);
    }
}
