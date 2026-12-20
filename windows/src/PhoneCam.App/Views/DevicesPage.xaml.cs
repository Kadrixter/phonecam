using System.Windows.Controls;
using PhoneCam.App.ViewModels;

namespace PhoneCam.App.Views;

public partial class DevicesPage : Page
{
    public DevicesPage(DevicesViewModel vm)
    {
        DataContext = vm;
        InitializeComponent();
    }
}
