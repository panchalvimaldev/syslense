using SysLense.Core.Text;

namespace SysLense.Core.Logs;

/// <summary>
/// The checks a custom log source must pass, shared by the Agent (at start-up and on every reload of agent.json) and
/// the App (before it saves a source from Settings), so both accept exactly the same definitions.
/// </summary>
public static class AppLogSourceRules
{
    /// <summary>Longest source name.</summary>
    public const int MaxNameLength = 64;

    /// <summary>Readable problems with <paramref name="source"/> (empty if it is valid). Names are checked for presence and length, not uniqueness.</summary>
    public static IReadOnlyList<string> Validate(AppLogSourceOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var errors = new List<string>();
        var prefix = $"SysLense:Collectors:AppLogs:Sources '{source.Name}'";
        if (!IsValidName(source.Name))
        {
            errors.Add($"SysLense:Collectors:AppLogs:Sources: every source needs a unique Name of at most {MaxNameLength} characters ('{source.Name}').");
        }

        if (string.IsNullOrWhiteSpace(source.Folder))
        {
            errors.Add($"{prefix}: Folder is required.");
        }

        if (string.IsNullOrWhiteSpace(source.FilePattern) || source.FilePattern.IndexOfAny(['\\', '/']) >= 0)
        {
            errors.Add($"{prefix}: FilePattern must be a file name pattern such as *.log (no folders).");
        }

        if (AppLogFormat.Validate(source) is { } formatError)
        {
            errors.Add($"{prefix}: {formatError}");
        }

        foreach (var pattern in source.Redact)
        {
            if (TextRedactor.Validate(pattern) is { } error)
            {
                errors.Add($"SysLense:Collectors:AppLogs:Sources '{source.Name}':Redact: '{pattern}' is not a valid regular expression: {error}");
            }
        }

        return errors;
    }

    /// <summary>True if <paramref name="name"/> is non-blank and at most <see cref="MaxNameLength"/> characters.</summary>
    public static bool IsValidName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= MaxNameLength;
}
