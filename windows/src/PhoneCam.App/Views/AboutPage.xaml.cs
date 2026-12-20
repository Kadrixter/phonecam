using System.Windows.Controls;
using PhoneCam.App.ViewModels;

namespace PhoneCam.App.Views;

public partial class AboutPage : Page
{
    public AboutPage(AboutViewModel vm)
    {
        DataContext = vm;
        InitializeComponent();
    }
}
