using MultiAudioRouter.ViewModels;

namespace MultiAudioRouter;

public partial class MasterVolumeControl : System.Windows.Controls.UserControl
{
    public MasterVolumeControl() => InitializeComponent();

    private void ResetLevel(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is MasterVolumeViewModel master) master.Percent = 100;
        e.Handled = true;
    }
}
