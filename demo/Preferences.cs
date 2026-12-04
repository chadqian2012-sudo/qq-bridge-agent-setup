using System.Text.Json;

namespace QqBridgeDirect;

internal sealed record SavedModel(string Id, string Effort, string Tier, bool Search);

internal sealed class Preferences
{
    public ModelProvider Provider { get; set; }
    public string CustomBase { get; set; } = "";
    public ModelProtocol CustomProtocol { get; set; } = ModelProtocol.ChatCompletions;
    public bool Proxy { get; set; }
    public Dictionary<string, SavedModel> Selection { get; set; } = new();
    public string GatewayFile { get; set; } = "";
    public string Http { get; set; } = "http://127.0.0.1:3000";
    public string WebSocket { get; set; } = "ws://127.0.0.1:3001";
    public string Bot { get; set; } = "";
    public string Group { get; set; } = "";

    public static string DefaultFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "QQBridgeDirect", "settings.json");

    public static Preferences Load(string file)
    {
        if (!File.Exists(file)) return new();
        var settings = JsonSerializer.Deserialize<Preferences>(File.ReadAllBytes(file)) ?? new();
        settings.Selection ??= new();
        return settings;
    }

    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temporary, file, true);
        }
        finally { File.Delete(temporary); }
    }
}
