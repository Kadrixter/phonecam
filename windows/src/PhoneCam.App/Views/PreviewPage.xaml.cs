using System.Windows.Controls;
using PhoneCam.App.ViewModels;

namespace PhoneCam.App.Views;

public partial class PreviewPage : Page
{
    public PreviewPage(PreviewViewModel vm)
    {
        DataContext = vm;
        InitializeComponent();
        Video.HasVideoChanged += vm.OnViewHasVideoChanged;
        Video.PreviewClicked += vm.OnPreviewClicked;
        Video.PreviewDoubleClicked += () => vm.FullScreenCommand.Execute(null);
    }
}
