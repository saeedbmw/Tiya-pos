using System.Windows;

namespace TiyaPos;

/// <summary>
/// Centralized fixed-window sizing for the desktop application.
/// Dialogs keep a deliberate design size, clamped to the current monitor work area.
/// The dashboard fills the monitor work area without exposing resize controls.
/// </summary>
internal static class WindowLayoutService
{
    public static void ApplyFixed(Window window, double designWidth, double designHeight)
    {
        ArgumentNullException.ThrowIfNull(window);

        var workArea = SystemParameters.WorkArea;
        var availableWidth = Math.Max(360, workArea.Width * 0.94);
        var availableHeight = Math.Max(320, workArea.Height * 0.92);

        var width = Math.Min(designWidth, availableWidth);
        var height = Math.Min(designHeight, availableHeight);

        window.SizeToContent = SizeToContent.Manual;
        window.WindowState = WindowState.Normal;
        window.ResizeMode = ResizeMode.NoResize;
        window.WindowStyle = WindowStyle.SingleBorderWindow;
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        window.Width = width;
        window.Height = height;
        window.MinWidth = width;
        window.MaxWidth = width;
        window.MinHeight = height;
        window.MaxHeight = height;
    }

    public static void ApplyDashboard(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        // A borderless maximized WPF window can cover the taskbar on some
        // Windows configurations. Size it to the monitor work area instead.
        var workArea = SystemParameters.WorkArea;
        window.ResizeMode = ResizeMode.NoResize;
        window.WindowStyle = WindowStyle.None;
        window.WindowState = WindowState.Normal;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.SizeToContent = SizeToContent.Manual;
        window.Left = workArea.Left;
        window.Top = workArea.Top;
        window.Width = workArea.Width;
        window.Height = workArea.Height;
    }
}
