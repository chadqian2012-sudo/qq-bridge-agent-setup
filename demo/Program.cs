global using System.IO;
global using System.Net.Http;
using System.Windows;

namespace QqBridgeDirect;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var instance = new Mutex(initiallyOwned: true, @"Local\QQBridgeDirect", out var first);
        if (!first)
            return;

        var application = new Application();
        application.Run(new MainForm(Preferences.DefaultFile, Environment.ProcessPath! + ".watch"));
    }
}
