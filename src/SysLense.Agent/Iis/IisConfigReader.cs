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
    string? Problem,
    IReadOnlyList<IisBinding>? Bindings = null,
    IisRequestFiltering? RequestFiltering = null);

/// <summary>
/// Reads IIS sites, their log settings, bindings and request filtering from <c>applicationHost.config</c>
/// (SPEC §5). Pure; never throws for content.
/// </summary>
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

            var bindings = site.Element("bindings")?.Elements("binding")
                .Select(b => new IisBinding(b.Attribute("protocol")?.Value ?? "http", b.Attribute("bindingInformation")?.Value ?? string.Empty))
                .ToList() ?? [];
            result.Add(new IisSiteConfig(id, name, problem is null ? directory : null, format, enabled, fields, problem, bindings,
                RequestFiltering(doc.Root!, name)));
        }

        return result;
    }

    /// <summary>
    /// File extension filtering for a site: the server-level section, then the <c>&lt;location path="site"&gt;</c>
    /// section, applied in order (<c>clear</c>, <c>remove</c>, <c>add</c>), as IIS merges them.
    /// </summary>
    internal static IisRequestFiltering RequestFiltering(XElement root, string siteName)
    {
        var allowUnlisted = true;
        var rules = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var sections = new[] { root }
            .Concat(root.Elements("location").Where(l => string.Equals(l.Attribute("path")?.Value, siteName, StringComparison.OrdinalIgnoreCase)))
            .Select(scope => scope.Element("system.webServer")?.Element("security")?.Element("requestFiltering")?.Element("fileExtensions"))
            .OfType<XElement>();
        foreach (var section in sections)
        {
            if (section.Attribute("allowUnlisted")?.Value is { } unlisted)
            {
                allowUnlisted = !string.Equals(unlisted, "false", StringComparison.OrdinalIgnoreCase);
            }

            foreach (var e in section.Elements())
            {
                var ext = e.Attribute("fileExtension")?.Value?.Trim().ToLowerInvariant();
                switch (e.Name.LocalName)
                {
                    case "clear":
                        rules.Clear();
                        break;
                    case "remove" when ext is not null:
                        rules.Remove(ext);
                        break;
                    case "add" when ext is not null:
                        rules[ext] = !string.Equals(e.Attribute("allowed")?.Value, "false", StringComparison.OrdinalIgnoreCase);
                        break;
                }
            }
        }

        return new IisRequestFiltering(allowUnlisted,
            [.. rules.Where(r => !r.Value).Select(r => r.Key).Order(StringComparer.Ordinal)],
            [.. rules.Where(r => r.Value).Select(r => r.Key).Order(StringComparer.Ordinal)]);
    }

    /// <summary>Maps <c>logExtFileFlags</c> ("Date, Time, BytesSent") to W3C field names, in W3C column order.</summary>
    public static IEnumerable<string> FlagsToFields(string flags) => IisLogFields.FlagsToFields(flags);

    /// <summary>The useful fields absent from <paramref name="fields"/>.</summary>
    public static IReadOnlyList<string> MissingUseful(IReadOnlyCollection<string> fields) => IisLogFields.MissingUseful(fields);
}
