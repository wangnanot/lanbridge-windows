using Microsoft.UI.Xaml;

namespace LanBridge.Desktop;

public partial class App : Application
{
    private MainWindow? window;
    private Mutex? instance;

    public App()
    {
        UnhandledException += (_, args) => RecordError(args.Message + Environment.NewLine + args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => RecordError(args.ExceptionObject);
        InitializeComponent();
    }

    private static void RecordError(object? error)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanBridge");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "desktop-startup-error.txt"), error?.ToString());
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        instance = new Mutex(true, @"Local\LanBridge.FieldAccess.Desktop", out var isFirst);
        if (!isFirst)
        {
            Tray.ShowExistingWindow();
            Exit();
            return;
        }
        var theme = Environment.GetCommandLineArgs().LastOrDefault() switch
        {
            "--light" => ElementTheme.Light,
            "--dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        window = new MainWindow(theme);
        window.Activate();
    }
}




