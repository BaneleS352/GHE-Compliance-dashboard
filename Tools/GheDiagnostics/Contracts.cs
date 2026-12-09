namespace GheDiagnostics;

/// <summary>One probe stage, optionally with operator-requested response detail.</summary>
public sealed record DiagnosticStage(
    string Name, bool Passed, string Code, string? Hint = null, string? Detail = null);

/// <summary>Ordered stage results for one check; the process exit code is
/// nonzero when any stage fails.</summary>
public sealed record DiagnosticReport(string Check, IReadOnlyList<DiagnosticStage> Stages)
{
    public bool Passed => Stages.All(stage => stage.Passed);

    public void WriteTo(TextWriter output)
    {
        output.WriteLine($"[{Check}] {(Passed ? "PASS" : "FAIL")}");
        foreach (var stage in Stages)
        {
            output.WriteLine($"  {(stage.Passed ? "ok  " : "fail")} {stage.Name}: {stage.Code}");
            if (!stage.Passed && stage.Hint is not null)
            {
                output.WriteLine($"       hint: {stage.Hint}");
            }
            if (stage.Detail is not null)
            {
                using var reader = new StringReader(stage.Detail);
                while (reader.ReadLine() is { } line)
                {
                    output.WriteLine($"       {line}");
                }
            }
        }
    }
}

/// <summary>Loads configuration with the development precedence: process
/// environment first, then the repository file for the service. Values are
/// never printed by diagnostics.</summary>
public sealed class DiagnosticConfig
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    private DiagnosticConfig()
    {
    }

    public static DiagnosticConfig Load(params string[] envFiles)
    {
        var config = new DiagnosticConfig();
        foreach (var file in envFiles)
        {
            if (!File.Exists(file))
            {
                continue;
            }

            foreach (var line in File.ReadAllLines(file))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#') || !trimmed.Contains('='))
                {
                    continue;
                }

                var separator = trimmed.IndexOf('=');
                var key = trimmed[..separator].Trim();
                var value = trimmed[(separator + 1)..].Trim().Trim('"').Trim('\'');
                config._values[key] = value;
            }
        }

        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
            {
                config._values[key] = value;
            }
        }

        return config;
    }

    public string? this[string key] => _values.TryGetValue(key, out var value) ? value : null;

    public string? Get(string key) => this[key];
}
