namespace SysLense.Agent.Collection;

/// <summary>Extracts the IIS application pool name from a <c>w3wp.exe</c> command line (<c>-ap "PoolName"</c>).</summary>
internal static class AppPoolName
{
    /// <summary>Returns the pool name, or null if the command line has no <c>-ap</c> argument.</summary>
    public static string? FromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        var tokens = Tokenize(commandLine);
        for (var i = 0; i < tokens.Count - 1; i++)
        {
            if (string.Equals(tokens[i], "-ap", StringComparison.OrdinalIgnoreCase))
            {
                var name = tokens[i + 1];
                return name.Length == 0 ? null : name;
            }
        }

        return null;
    }

    /// <summary>Splits on whitespace, honouring double quotes (quotes are removed).</summary>
    private static List<string> Tokenize(string s)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        foreach (var c in s)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }

        if (hasToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}
