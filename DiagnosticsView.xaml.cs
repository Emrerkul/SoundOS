using System.Windows;
using MultiAudioRouter.ViewModels;

namespace MultiAudioRouter;

public partial class DiagnosticsView : System.Windows.Controls.UserControl
{
    public DiagnosticsView() => InitializeComponent();

    private void OpenCheck(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel main &&
            sender is FrameworkElement {DataContext: DiagnosticsViewModel.DeviceRow row} &&
            main.OutputDevices.Contains(row.Device))
            new DeviceCheckWindow(main,row.Device) {Owner=Window.GetWindow(this)}.ShowDialog();
    }

    private void OpenSync(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel main) return;
        main.SelectedTabIndex=0;
        if (!main.IsSyncPanelExpanded) main.ToggleSyncPanelCommand.Execute(null);
    }

    private void ShowExport(object sender, RoutedEventArgs e)
    {
        SaveButton.Focus();
        ExportPanel.BringIntoView();
    }
}
