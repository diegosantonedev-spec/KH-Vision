using System.Reflection;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using KHvision.App.ViewModels;
using KHvision.App.Views;
using KHvision.Core.Models;
using KHvision.Engine.Audio;
using KHvision.Engine.Diagnostics;
using KHvision.Engine.Network;
using KHvision.Engine.Projects;
using KHvision.Engine.Settings;
using KHvision.Engine.Timers;
using KHvision.Engine.Video;

namespace KHvision.App;

public partial class App : Application
{
    private RotatingFileLogger? _logger;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _logger = new RotatingFileLogger();
            RegisterGlobalExceptionHandlers(_logger);

            string version = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion ?? "unknown";
            _logger.Info("App", $"Avvio KHvision v{version} | OS={Environment.OSVersion} | .NET={Environment.Version}");

            var settingsService = new JsonAppSettingsService(_logger);
            AppSettings appSettings = settingsService.Load();
            var (canvasW, canvasH) = AppSettings.ParseCanvasPreset(appSettings.Video.CanvasPreset);

            var sourceProvider = new SystemSourceProvider();
            var audioEngine = new WasapiAudioEngine(_logger);
            audioEngine.SetLimiterCeilingDb(appSettings.Audio.LimiterCeilingDb);

            var switcherEngine = new D3D11VideoCompositor(
                audioEngine,
                _logger,
                canvasWidth: canvasW,
                canvasHeight: canvasH,
                initialTargetFps: appSettings.Video.TargetFps);

            var projectService = new JsonProjectService(_logger);
            var khTimerConnector = new HttpKhTimerConnector(_logger);
            var webRemoteServer = new LanWebRemoteServer(_logger);

            var mainViewModel = new MainWindowViewModel(
                sourceProvider,
                switcherEngine,
                audioEngine,
                projectService,
                khTimerConnector,
                webRemoteServer,
                settingsService,
                appSettings,
                _logger);

            desktop.MainWindow = new MainWindow
            {
                DataContext = mainViewModel
            };

            desktop.Exit += (_, _) =>
            {
                _logger?.Info("App", "Chiusura pulita KHvision completata");
                _logger?.Dispose();
                _logger = null;
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void RegisterGlobalExceptionHandlers(RotatingFileLogger logger)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                logger.Error("Unhandled", $"Eccezione non gestita (IsTerminating={args.IsTerminating})", ex);
            }
            else
            {
                logger.Error("Unhandled", $"Eccezione non gestita: {args.ExceptionObject} (IsTerminating={args.IsTerminating})");
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            logger.Error("UnhandledTask", "Eccezione asincrona non osservata intercettata", args.Exception);
            args.SetObserved();
        };
    }
}
