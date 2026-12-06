using System.Windows;
using System.Windows.Controls.Primitives;

namespace TclRemote;

public sealed class RemoteRepeatButton : RepeatButton
{
    static RemoteRepeatButton()
    {
        DelayProperty.OverrideMetadata(typeof(RemoteRepeatButton), new FrameworkPropertyMetadata(360));
        IntervalProperty.OverrideMetadata(typeof(RemoteRepeatButton), new FrameworkPropertyMetadata(130));
    }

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
