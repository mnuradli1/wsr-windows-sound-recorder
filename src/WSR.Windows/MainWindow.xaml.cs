using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Windows.ViewModels;

namespace WSR.Windows;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel(new WindowsAudioRecorder(), new ProviderAIService());
    }

    private void RecordingItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem item || item.IsSelected)
        {
            return;
        }

        item.IsSelected = true;
        item.Focus();
    }
}
