using System.Windows;
using System.Windows.Controls.Primitives;

namespace TclRemote;

public sealed class DirectionRepeatButton : RepeatButton
{
    internal bool IsRepeating { get; private set; }

    protected override void OnClick()
    {
        base.OnClick();
        IsRepeating = IsPressed;
    }

    protected override void OnIsPressedChanged(DependencyPropertyChangedEventArgs e)
    {
        IsRepeating = false;
        base.OnIsPressedChanged(e);
    }
}
