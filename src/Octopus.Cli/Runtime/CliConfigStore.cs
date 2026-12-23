using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.Cli.Runtime;

/// <summary>CLI-specific persistent preferences stored beside remote keys (<c>&lt;DataDirectory&gt;/remote/cli-config.json</c>).</summary>
internal sealed class CliConfigModel
{
    /// <summary>
    /// Whether the headless CLI daemon automatically trusts devices signed in to the same account without
    /// requiring the 8-character access password. Disabled by default for personal machines (design/cli/01 §6).
    /// </summary>
    public bool TrustAccountDevices { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(CliConfigModel))]
internal sealed partial class CliConfigJsonContext : JsonSerializerContext;

internal sealed class CliConfigStore(string dataDirectory)
{
    private readonly string _filePath = Path.Combine(Path.GetFullPath(dataDirectory), "remote", "cli-config.json");

    public CliConfigModel Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new CliConfigModel();
            }
            var text = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize(text, CliConfigJsonContext.Default.CliConfigModel) ?? new CliConfigModel();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new CliConfigModel();
        }
    }

    public void Save(CliConfigModel model)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var temp = _filePath + ".tmp";
        var json = JsonSerializer.Serialize(model, CliConfigJsonContext.Default.CliConfigModel);
        File.WriteAllText(temp, json);
        File.Move(temp, _filePath, overwrite: true);
    }
}
