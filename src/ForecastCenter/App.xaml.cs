using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;

namespace ForecastCenter;

public partial class App : Application
{
    private MainWindow? _window;
    internal static Task<CoreWebView2Environment>? SharedWebViewEnvironmentTask { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            try
            {
                var folder = AppIdentity.DataRoot;
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "startup-error.txt"), $"{DateTimeOffset.Now:O}\n{args.Message}\n{args.Exception}");
            }
            catch { }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppIdentity.ApplyProcessIdentity();
        // Start WebView2 browser-process startup in parallel with window construction and XAML parsing.
        EnsureWebViewEnvironment();
        _window = new MainWindow();
        _window.Activate();
    }

    internal static Task<CoreWebView2Environment> EnsureWebViewEnvironment()
    {
        if (SharedWebViewEnvironmentTask is { IsFaulted: false, IsCanceled: false } existing)
            return existing;
        return SharedWebViewEnvironmentTask = CoreWebView2Environment.CreateWithOptionsAsync(
            "",
            Path.Combine(AppIdentity.DataRoot, "WebView2"),
            new CoreWebView2EnvironmentOptions()).AsTask();
    }
}
