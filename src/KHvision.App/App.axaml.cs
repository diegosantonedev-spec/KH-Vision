using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using KHvision.App.ViewModels;
using KHvision.App.Views;
using KHvision.Engine.Audio;
using KHvision.Engine.Video;

namespace KHvision.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var sourceProvider = new SystemSourceProvider();
            var audioEngine = new WasapiAudioEngine();
            var switcherEngine = new D3D11VideoCompositor(audioEngine);

            var mainViewModel = new MainWindowViewModel(
                sourceProvider,
                switcherEngine,
                audioEngine);

            desktop.MainWindow = new MainWindow
            {
                DataContext = mainViewModel
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
