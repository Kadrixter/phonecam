using System.Windows.Controls;
using PhoneCam.App.ViewModels;

namespace PhoneCam.App.Views;

public partial class OutputsPage : Page
{
    public OutputsPage(OutputsViewModel vm)
    {
        DataContext = vm;
        InitializeComponent();
        // Po powrocie na stronę sprawdzamy ponownie NDI Runtime (mógł zostać doinstalowany).
        Loaded += (_, _) => vm.Ndi.RecheckRuntime();
    }
}
