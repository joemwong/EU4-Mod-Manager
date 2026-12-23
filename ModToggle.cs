using System.Windows;
using System.Windows.Controls;

namespace Eu4ModManager;

public sealed class ModToggle : CheckBox
{
    public event RoutedEventHandler? UserToggled;

    protected override void OnToggle()
    {
        base.OnToggle();
        UserToggled?.Invoke(this, new RoutedEventArgs());
    }
}
