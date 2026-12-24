using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace Ajp.Remote.Client;

public partial class App : Application
{
    // Held until the process ends; Windows releases them.
    private static Mutex? _instance;
    private static EventWaitHandle? _showRequest;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var directory = ReadDataDirectory(e.Args);
        var isBackground = e.Args.Contains(StartupRegistration.BackgroundArgument);

        // Two windows with the same identity would fight for the same ID: a second start only shows the first one.
        // The default folder keeps the name it had as DeskLume, so an old copy still running counts as the same window.
        var instanceKey = string.Equals(directory, DefaultDirectory, StringComparison.OrdinalIgnoreCase) ? LegacyDefaultDirectory : directory;
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instanceKey.ToUpperInvariant())));
        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\AjpRemote.Show.{name}");
        _instance = new Mutex(initiallyOwned: true, $@"Local\AjpRemote.{name}", out var isFirst);
        if (!isFirst)
        {
            if (!isBackground)
            {
                _showRequest.Set();
            }

            Shutdown();
            return;
        }

        var window = new MainWindow(new ProfileStore(directory));
        MainWindow = window;
        ThreadPool.RegisterWaitForSingleObject(
            _showRequest, (_, _) => Dispatcher.BeginInvoke(window.ShowFromTray), null, Timeout.Infinite, executeOnlyOnce: false);
        SessionEnding += (_, _) => window.PrepareForWindowsShutdown();
        if (!isBackground)
        {
            window.Show();
        }

        window.StartInternet();
    }

    /// <summary>"--data folder" keeps a separate identity, for example to run two copies on one PC during tests.</summary>
    private static string ReadDataDirectory(string[] arguments)
    {
        var index = Array.IndexOf(arguments, "--data");
        return index >= 0 && index + 1 < arguments.Length
            ? Path.GetFullPath(arguments[index + 1])
            : DefaultDirectory;
    }

    private static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Deskfly");

    private static string LegacyDefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskLume");
}
