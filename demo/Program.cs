global using System.IO;
global using System.Net.Http;
using System.Windows;

namespace QqBridgeDirect;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var showWindow = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\QQBridgeDirect.ShowWindow");
        using var instance = new Mutex(initiallyOwned: true, @"Local\QQBridgeDirect", out var first);
        if (!first)
        {
            showWindow.Set();
            return;
        }

        var application = new Application();
        var window = new MainForm(Preferences.DefaultFile, Environment.ProcessPath! + ".watch");
        var registration = ThreadPool.RegisterWaitForSingleObject(showWindow,
            (_, _) => window.Dispatcher.InvokeAsync(window.RestoreWindow), null, Timeout.Infinite, false);
        try { application.Run(window); }
        finally { registration.Unregister(null); }
    }
}
