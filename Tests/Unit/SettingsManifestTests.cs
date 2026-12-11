using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Backend.Configuration;

namespace Tests.Unit;

/// <summary>
/// Settings manifest contract (docs/SINGLE-SOURCE-OF-TRUTH-AUDIT.md F9):
/// every <see cref="AppSettings"/> constant is listed once in
/// <c>contracts/settings.json</c>, and each alias recorded for a deployment
/// surface actually exists in <c>.env.example</c> or <c>docker-compose.yml</c>.
/// </summary>
[Category("Unit")]
public sealed class SettingsManifestTests
{
    private sealed record Entry(string Name, string? EnvExample, string? Compose);

    private static (List<Entry> Entries, string Root) Load()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "contracts", "settings.json");
            if (File.Exists(candidate))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(candidate));
                var entries = document.RootElement.GetProperty("settings").EnumerateArray()
                    .Select(setting => new Entry(
                        setting.GetProperty("name").GetString()!,
                        setting.TryGetProperty("envExample", out var env) ? env.GetString() : null,
                        setting.TryGetProperty("compose", out var compose) ? compose.GetString() : null))
                    .ToList();
                return (entries, directory.FullName);
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("contracts/settings.json was not found above the test directory.");
    }

    private static IEnumerable<string> Constants() =>
        typeof(AppSettings)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!);

    [Test]
    public void Every_setting_constant_is_in_the_manifest_exactly_once()
    {
        var (entries, _) = Load();
        var declared = entries.Select(entry => entry.Name).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(declared, Is.Unique);
            Assert.That(declared, Is.EquivalentTo(Constants()),
                "add or remove the entry in contracts/settings.json with the constant");
        });
    }

    [Test]
    public void Env_example_declares_each_manifest_alias()
    {
        var (entries, root) = Load();
        var lines = File.ReadAllLines(Path.Combine(root, ".env.example"))
            .Select(line => line.Trim())
            .ToList();
        foreach (var entry in entries.Where(entry => entry.EnvExample is not null))
        {
            Assert.That(lines.Any(line => line.StartsWith($"{entry.EnvExample}=", StringComparison.Ordinal)),
                Is.True, $".env.example must declare {entry.EnvExample} ({entry.Name})");
        }
    }

    [Test]
    public void Compose_forwards_each_manifest_alias()
    {
        var (entries, root) = Load();
        var compose = File.ReadAllText(Path.Combine(root, "docker-compose.yml"));
        foreach (var entry in entries.Where(entry => entry.Compose is not null))
        {
            Assert.That(Regex.IsMatch(compose, $@"\$\{{{Regex.Escape(entry.Compose!)}[:}}]"),
                Is.True, $"docker-compose.yml must forward ${{{entry.Compose}}} ({entry.Name})");
        }
    }
}
