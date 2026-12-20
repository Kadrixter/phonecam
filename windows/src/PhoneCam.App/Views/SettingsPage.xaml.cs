using System.Windows.Controls;
using PhoneCam.App.ViewModels;

namespace PhoneCam.App.Views;

public partial class SettingsPage : Page
{
    public SettingsPage(SettingsViewModel vm)
    {
        DataContext = vm;
        InitializeComponent();
    }
}
