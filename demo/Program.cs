namespace QqBridgeDirect;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var instance = new Mutex(initiallyOwned: true, @"Local\QQBridgeDirect", out var first);
        if (!first)
            return;

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
