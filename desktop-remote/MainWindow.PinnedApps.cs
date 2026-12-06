using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TclRemote;

public partial class MainWindow
{
    private const string PinDragFormat = "TclRemote.PinnedApp";
    private static readonly Brush PinDropBrush = new SolidColorBrush(Color.FromRgb(66, 52, 36));
    private (Button Button, Point Start)? pinDragCandidate;
    private string? draggedPin;
    private string? pinDropPackage;
    private Button? pinDropTarget;

    private void PinnedAppMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button button)
            pinDragCandidate = (button, e.GetPosition(PinnedAppItems));
    }

    private void PinnedAppMouseUp(object sender, MouseButtonEventArgs e) => pinDragCandidate = null;

    private void PinnedAppMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            pinDragCandidate = null;
            return;
        }

        if (pinDragCandidate is not { } candidate || !ReferenceEquals(sender, candidate.Button)
            || candidate.Button.Tag is not TvApp app)
            return;

        var distance = e.GetPosition(PinnedAppItems) - candidate.Start;
        if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        pinDragCandidate = null;
        draggedPin = app.Package;
        e.Handled = true;
        candidate.Button.ReleaseMouseCapture();
        candidate.Button.Opacity = 0.6;
        string? destination = null;
        try
        {
            var effect = DragDrop.DoDragDrop(candidate.Button, new DataObject(PinDragFormat, app.Package), DragDropEffects.Move);
            if (effect == DragDropEffects.Move)
                destination = pinDropPackage;
        }
        finally
        {
            SetPinDropTarget(null);
            candidate.Button.ClearValue(OpacityProperty);
            draggedPin = null;
            pinDropPackage = null;
        }

        if (destination is not null)
            MovePinnedApp(app.Package, destination);
    }

    private void PinnedAppDragOver(object sender, DragEventArgs e)
    {
        var target = GetPinDropTarget(sender, e);
        SetPinDropTarget(target);
        e.Effects = target is null ? DragDropEffects.None : DragDropEffects.Move;
        e.Handled = true;
    }

    private void PinnedAppDragLeave(object sender, DragEventArgs e)
    {
        if (ReferenceEquals(pinDropTarget, sender))
            SetPinDropTarget(null);
    }

    private void PinnedAppDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (GetPinDropTarget(sender, e)?.Tag is not TvApp app)
            return;

        pinDropPackage ??= app.Package;
        e.Effects = DragDropEffects.Move;
    }

    private Button? GetPinDropTarget(object sender, DragEventArgs e) =>
        sender is Button { Tag: TvApp app } button && draggedPin is string source && app.Package != source
        && (e.AllowedEffects & DragDropEffects.Move) != 0
        && (e.Data.GetData(PinDragFormat, autoConvert: false) as string) == source
            ? button : null;

    private void SetPinDropTarget(Button? target)
    {
        if (ReferenceEquals(target, pinDropTarget))
            return;

        pinDropTarget?.ClearValue(Control.BackgroundProperty);
        pinDropTarget = target;
        if (target is not null)
            target.Background = PinDropBrush;
    }

    private void MovePinnedApp(string source, string destination)
    {
        var from = Array.IndexOf(pinnedPackages, source);
        var to = Array.IndexOf(pinnedPackages, destination);
        if (from < 0 || to < 0 || from == to)
            return;

        var reordered = pinnedPackages.ToList();
        reordered.RemoveAt(from);
        reordered.Insert(to, source);
        if (!TrySavePins(reordered.ToArray()))
        {
            ShowNotice("Не удалось сохранить порядок закреплений.");
            return;
        }

        RefreshPinnedApps();
    }
}
