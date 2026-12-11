using System.Text.RegularExpressions;

namespace SysLense.Core.Tests;

/// <summary>
/// SysLense is a general-purpose product (AGENTS.md): product code must never name a customer, application,
/// database, URL, job, IP address or in-house tool. This scans every source file under <c>src/</c> for the
/// made-up fixture names (SPEC §12) and for documentation-range IP addresses (only fixtures use those).
/// Real names that must never appear can be listed, one per line, in the git-ignored
/// <c>tests/forbidden-names.local.txt</c>; the test reads it when it exists.
/// </summary>
public sealed class NoCustomerNamesTests
{
    /// <summary>Names used by the fixtures and examples; never in product code.</summary>
    private static readonly string[] s_fixtureNames =
    [
        "TenantA", "TenantB", "TenantC", "SampleApp", "ExampleArchiver", "SyncWorker", "WebAppPool",
        "/reports/detail", "/api/sync/v1", "/api/sync/v2", "BackupTool",
    ];

    private static readonly string[] s_scannedExtensions = [".cs", ".razor", ".json", ".css", ".js", ".csproj", ".props", ".html", ".txt"];

    private static readonly Regex s_documentationIp = new(@"\b(192\.0\.2|198\.51\.100|203\.0\.113)\.\d{1,3}\b", RegexOptions.CultureInvariant);

    [Fact]
    public void SourceCode_NamesNoCustomerApplicationOrFixture()
    {
        var root = RepositoryRoot();
        var names = s_fixtureNames.Concat(LocalNames(root)).ToArray();
        var files = SourceFiles(Path.Combine(root, "src")).ToList();
        files.Should().NotBeEmpty();

        var hits = new List<string>();
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var where = $"{Path.GetRelativePath(root, file)}:{i + 1}";
                hits.AddRange(names.Where(n => lines[i].Contains(n, StringComparison.OrdinalIgnoreCase)).Select(n => $"{where} contains '{n}'"));
                if (s_documentationIp.Match(lines[i]) is { Success: true } ip)
                {
                    hits.Add($"{where} contains the fixture IP address '{ip.Value}'");
                }
            }
        }

        hits.Should().BeEmpty("product code must stay general-purpose: everything comes from discovery or settings");
    }

    [Fact]
    public void TheScan_FindsAForbiddenName()
    {
        var line = "var db = \"TenantB\"; // from 198.51.100.7";

        s_fixtureNames.Any(n => line.Contains(n, StringComparison.OrdinalIgnoreCase)).Should().BeTrue();
        s_documentationIp.IsMatch(line).Should().BeTrue();
        s_documentationIp.IsMatch("10.0.0.5 and 127.0.0.1").Should().BeFalse();
    }

    private static IEnumerable<string> SourceFiles(string src) =>
        Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories)
            .Where(f => s_scannedExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part is "bin" or "obj"));

    private static IEnumerable<string> LocalNames(string root)
    {
        var file = Path.Combine(root, "tests", "forbidden-names.local.txt");
        return File.Exists(file)
            ? File.ReadAllLines(file).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))
            : [];
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SysLense.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("SysLense.sln not found above the test output folder.");
    }
}
