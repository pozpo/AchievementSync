using System.Windows;
using AchievementSync.Core.Enabler;
using AchievementSync.Desktop.Controls;

namespace AchievementSync.Desktop;

/// <summary>
/// Compatibility host that reuses the single Achievement Enabler page implementation.
/// MainWindow hosts the control directly; older callers can still open this wrapper.
/// </summary>
public sealed partial class AchievementEnablerWindow : Window
{
    public AchievementEnablerWindow(AchievementEnablerService service)
    {
        InitializeComponent();
        Content = new AchievementEnablerControl(service);
    }
}
