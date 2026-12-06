using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace TclRemote;

public partial class MainWindow
{
    private bool exitRequested;
    private IInputElement? focusBeforeClose;
    private Forms.NotifyIcon? trayIcon;
    private Forms.ContextMenuStrip? trayMenu;
    private Drawing.Icon? trayImage;

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (exitRequested)
            return;

        e.Cancel = true;
        _ = Dispatcher.InvokeAsync(ShowClosePrompt);
    }

    private void ShowClosePrompt()
    {
        if (closed.IsCancellationRequested || ClosePrompt.Visibility == Visibility.Visible)
            return;

        RestoreFromTray();
        focusBeforeClose = Keyboard.FocusedElement;
        WindowBody.IsEnabled = false;
        ClosePrompt.Visibility = Visibility.Visible;
        Keyboard.Focus(HideToTrayButton);
    }

    private void CancelCloseClicked(object sender, RoutedEventArgs e) => DismissClosePrompt();

    private void DismissClosePrompt()
    {
        ClosePrompt.Visibility = Visibility.Collapsed;
        WindowBody.IsEnabled = true;
        if (focusBeforeClose is UIElement { IsVisible: true, IsEnabled: true } previous)
            Keyboard.Focus(previous);
        focusBeforeClose = null;
    }

    private void HideToTrayClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            trayIcon ??= CreateTrayIcon();
            trayIcon.Visible = true;
        }
        catch (Exception error) when (error is IOException or ArgumentException or Win32Exception)
        {
            DisposeTrayIcon();
            DismissClosePrompt();
            ShowNotice("Не удалось свернуть пульт в область уведомлений.");
            return;
        }

        DismissClosePrompt();
        Hide();
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        using var stream = Application.GetResourceStream(
            new Uri("pack://application:,,,/TCL-Remote;component/TCL-Remote.ico"))?.Stream;
        using var source = stream is null ? null : new Drawing.Icon(stream);
        trayImage = (Drawing.Icon)(source ?? Drawing.SystemIcons.Application).Clone();

        trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Items.Add("Открыть пульт", null, (_, _) => Dispatcher.InvokeAsync(RestoreFromTray));
        trayMenu.Items.Add("Закрыть полностью", null, (_, _) => Dispatcher.InvokeAsync(ExitRemote));
        var icon = new Forms.NotifyIcon { Icon = trayImage, Text = "Пульт TCL", ContextMenuStrip = trayMenu };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                _ = Dispatcher.InvokeAsync(RestoreFromTray);
        };
        return icon;
    }

    private void RestoreFromTray()
    {
        if (closed.IsCancellationRequested)
            return;

        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        if (trayIcon is not null)
            trayIcon.Visible = false;
    }

    private void ExitClicked(object sender, RoutedEventArgs e) => ExitRemote();

    private void ExitRemote()
    {
        if (closed.IsCancellationRequested)
            return;

        exitRequested = true;
        Close();
    }

    private void DisposeTrayIcon()
    {
        trayIcon?.Dispose();
        trayMenu?.Dispose();
        trayImage?.Dispose();
        trayIcon = null;
        trayMenu = null;
        trayImage = null;
    }
}
