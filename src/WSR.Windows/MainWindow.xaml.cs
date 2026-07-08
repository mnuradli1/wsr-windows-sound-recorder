using System.Windows;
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
}
