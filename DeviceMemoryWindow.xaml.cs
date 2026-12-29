using System.Windows;
using MultiAudioRouter.Localization;
using MultiAudioRouter.Services;
using MultiAudioRouter.ViewModels;

namespace MultiAudioRouter;

public partial class DeviceMemoryWindow : Window
{
    private readonly MainViewModel _main;
    private readonly string _id;
    private static LocalizationService Texts => LocalizationService.Instance;

    public DeviceMemoryWindow(MainViewModel main, OutputDeviceViewModel device)
    {
        _main = main;
        _id = device.Id;
        InitializeComponent();
        DataContext = Texts;
        DeviceTitle.Text = device.WindowsName;
        Identity.Text = _id;
        var preference = main.PreferenceFor(_id);
        AliasBox.Text = preference.Alias;
        Favorite.IsChecked = preference.Favorite;
        Restore.IsChecked = preference.RestoreSelection;
        Offline.ItemsSource = main.OfflineDevices();
        if (Offline.Items.Count == 0) Previous.Visibility = Visibility.Collapsed;
    }

    private void SaveDevice(object sender, RoutedEventArgs e) => Apply();

    private void ResetDevice(object sender, RoutedEventArgs e)
    {
        if (Confirm(Texts["memory.reset"] + " · " + DeviceTitle.Text))
            Apply(reset: true);
    }

    private void ImportDevice(object sender, RoutedEventArgs e)
    {
        if (Offline.SelectedItem is OfflineDevice source &&
            Confirm($"{source.Label} → {DeviceTitle.Text}"))
            Apply(importId: source.Id);
    }

    private bool Confirm(string action) =>
        System.Windows.MessageBox.Show(this, action + "\n\n" + Texts["memory.confirm"], Title,
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void Apply(bool reset = false, string? importId = null)
    {
        var preference = new DevicePreference(DeviceTitle.Text, AliasBox.Text, Favorite.IsChecked == true,
            Restore.IsChecked == true);
        if (!_main.EditDevice(_id, preference, reset, importId))
        {
            System.Windows.MessageBox.Show(this, Texts["memory.changed"], Title, MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = false;
            return;
        }
        DialogResult = true;
    }
}
