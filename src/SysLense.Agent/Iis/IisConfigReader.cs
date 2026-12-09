using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Iis;

/// <summary>Logging configuration of one site, resolved from the site and <c>siteDefaults</c> elements.</summary>
internal sealed record IisSiteConfig(
    int Id,
    string Name,
    string? LogDirectory,
    string LogFormat,
    bool LoggingEnabled,
    IReadOnlyList<string> ConfiguredFields,
    string? Problem);

/// <summary>Reads IIS sites and their log settings from <c>applicationHost.config</c> (SPEC §5.2). Pure; never throws for content.</summary>
internal static class IisConfigReader
{
    public const string DefaultConfigPath = @"%windir%\System32\inetsrv\config\applicationHost.config";
    public const string DefaultLogDirectory = @"%SystemDrive%\inetpub\logs\LogFiles";

    /// <summary>IIS default when <c>logExtFileFlags</c> is not set anywhere.</summary>
    public const string DefaultFlags = IisLogFields.DefaultFlags;

    /// <summary>Parses the configuration. <paramref name="expand"/> resolves environment variables in paths.</summary>
    public static IReadOnlyList<IisSiteConfig> Parse(string xml, Func<string, string> expand)
    {
        ArgumentNullException.ThrowIfNull(expand);
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"applicationHost.config is not valid XML: {ex.Message}", ex);
        }

        var host = doc.Root?.Element("system.applicationHost");
        var sites = host?.Element("sites");
        if (sites is null)
        {
            return [];
        }

        var central = host?.Element("log")?.Attribute("centralLogFileMode")?.Value;
        var centralProblem = string.Equals(central, "CentralW3C", StringComparison.OrdinalIgnoreCase)
            || string.Equals(central, "CentralBinary", StringComparison.OrdinalIgnoreCase)
            ? $"Server-wide central logging ({central}) is not supported yet; switch IIS logging to per site (centralLogFileMode=\"Site\")."
            : null;

        var defaults = sites.Element("siteDefaults")?.Element("logFile");
        var result = new List<IisSiteConfig>();
        foreach (var site in sites.Elements("site"))
        {
            if (!int.TryParse(site.Attribute("id")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                continue;
            }

            var name = site.Attribute("name")?.Value ?? $"Site {id}";
            var log = site.Element("logFile");
            string Setting(string attribute, string fallback) =>
                log?.Attribute(attribute)?.Value ?? defaults?.Attribute(attribute)?.Value ?? fallback;

            var format = Setting("logFormat", "W3C");
            var enabled = !string.Equals(Setting("enabled", "true"), "false", StringComparison.OrdinalIgnoreCase);
            var target = Setting("logTargetW3C", "File");
            var directory = Path.Combine(expand(Setting("directory", DefaultLogDirectory)), "W3SVC" + id.ToString(CultureInfo.InvariantCulture));

            var fields = FlagsToFields(Setting("logExtFileFlags", DefaultFlags)).ToList();
            var custom = (log?.Element("customFields") ?? defaults?.Element("customFields"))?.Elements("add")
                .Select(a => a.Attribute("logFieldName")?.Value).OfType<string>() ?? [];
            fields.AddRange(custom);

            var problem = centralProblem
                ?? (!enabled ? "Logging is disabled for this site."
                : !string.Equals(format, "W3C", StringComparison.OrdinalIgnoreCase) ? $"Log format {format} is not supported; switch the site to W3C."
                : !target.Contains("File", StringComparison.OrdinalIgnoreCase) ? $"Logs are written to {target} only, not to files; set logTargetW3C to include File."
                : null);

            result.Add(new IisSiteConfig(id, name, problem is null ? directory : null, format, enabled, fields, problem));
        }

        return result;
    }

    /// <summary>Maps <c>logExtFileFlags</c> ("Date, Time, BytesSent") to W3C field names, in W3C column order.</summary>
    public static IEnumerable<string> FlagsToFields(string flags) => IisLogFields.FlagsToFields(flags);

    /// <summary>The useful fields absent from <paramref name="fields"/>.</summary>
    public static IReadOnlyList<string> MissingUseful(IReadOnlyCollection<string> fields) => IisLogFields.MissingUseful(fields);
}
