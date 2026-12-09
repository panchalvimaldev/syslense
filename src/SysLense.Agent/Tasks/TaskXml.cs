using SysLense.Core.Logs;
using SysLense.Core.Text;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using SysLense.Agent.Collection;

namespace SysLense.Agent.Tasks;

/// <summary>What a task's XML definition says (Task Scheduler schema 1.2+).</summary>
/// <param name="RunAs">User or group id of the principal (a SID or account name).</param>
/// <param name="Actions">Readable actions with secrets masked.</param>
/// <param name="Triggers">Readable triggers.</param>
/// <param name="ExecutionTimeLimit">ISO 8601 duration, or null when unlimited.</param>
internal sealed record TaskDefinitionInfo(
    string? Author,
    string? RunAs,
    IReadOnlyList<string> Actions,
    IReadOnlyList<string> Triggers,
    string? ExecutionTimeLimit);

/// <summary>Parses Task Scheduler XML into readable actions and triggers ("Daily at 04:00").</summary>
internal static class TaskXml
{
    private const int MaxActionLength = 500;
    private static readonly XNamespace s_ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public static TaskDefinitionInfo Parse(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return new TaskDefinitionInfo(null, null, [], [], null);
        }

        XElement root;
        try
        {
            root = XDocument.Parse(xml).Root ?? throw new XmlException("No root element.");
        }
        catch (XmlException)
        {
            return new TaskDefinitionInfo(null, null, [], ["(definition could not be read)"], null);
        }

        var ns = root.Name.Namespace == XNamespace.None ? XNamespace.None : s_ns;
        var author = root.Element(ns + "RegistrationInfo")?.Element(ns + "Author")?.Value;
        var principal = root.Element(ns + "Principals")?.Element(ns + "Principal");
        var runAs = principal?.Element(ns + "UserId")?.Value ?? principal?.Element(ns + "GroupId")?.Value;
        var limit = root.Element(ns + "Settings")?.Element(ns + "ExecutionTimeLimit")?.Value;

        var actions = root.Element(ns + "Actions")?.Elements().Select(a => Action(a, ns)).ToList() ?? [];
        var triggers = root.Element(ns + "Triggers")?.Elements().Select(t => Trigger(t, ns)).ToList() ?? [];

        return new TaskDefinitionInfo(
            string.IsNullOrWhiteSpace(author) ? null : author.Trim(),
            string.IsNullOrWhiteSpace(runAs) ? null : runAs.Trim(),
            actions,
            triggers,
            string.IsNullOrWhiteSpace(limit) || limit is "PT0S" or "P0D" ? null : limit.Trim());
    }

    /// <summary>Readable name of well-known service account SIDs.</summary>
    public static string? WellKnownAccount(string? sidOrName) => sidOrName switch
    {
        "S-1-5-18" => "SYSTEM",
        "S-1-5-19" => "LOCAL SERVICE",
        "S-1-5-20" => "NETWORK SERVICE",
        "S-1-5-32-544" => "Administrators",
        "S-1-5-32-545" => "Users",
        "S-1-5-4" => "INTERACTIVE",
        _ => sidOrName,
    };

    internal static string Action(XElement a, XNamespace ns)
    {
        string? V(string name) => a.Element(ns + name)?.Value.Trim();
        var text = a.Name.LocalName switch
        {
            "Exec" => string.Join(' ', new[] { Quote(V("Command")), V("Arguments") }.Where(s => !string.IsNullOrEmpty(s))),
            "ComHandler" => $"COM handler {V("ClassId")}",
            "SendEmail" => "Send e-mail (deprecated action)",
            "ShowMessage" => "Show message (deprecated action)",
            var other => other,
        };

        text = TextRedactor.MaskCredentials(text);
        return text.Length > MaxActionLength ? text[..MaxActionLength] + "…" : text;
    }

    internal static string Trigger(XElement t, XNamespace ns)
    {
        string? V(string name) => t.Element(ns + name)?.Value.Trim();
        var at = Clock(V("StartBoundary"));
        var text = t.Name.LocalName switch
        {
            "CalendarTrigger" => Calendar(t, ns, at),
            "TimeTrigger" => $"Once at {Date(V("StartBoundary"))}",
            "BootTrigger" => "At startup" + Delay(V("Delay")),
            "LogonTrigger" => (V("UserId") is null ? "At log on of any user" : "At log on of a specific user") + Delay(V("Delay")),
            "IdleTrigger" => "When the computer is idle",
            "EventTrigger" => "On an event" + Delay(V("Delay")),
            "RegistrationTrigger" => "When the task is created or modified" + Delay(V("Delay")),
            "SessionStateChangeTrigger" => "On session state change (" + (V("StateChange") ?? "?") + ")",
            "WnfStateChangeTrigger" => "On a system state change",
            var other => other,
        };

        var repetition = t.Element(ns + "Repetition");
        if (repetition?.Element(ns + "Interval")?.Value is { Length: > 0 } interval)
        {
            var duration = repetition.Element(ns + "Duration")?.Value;
            text += $", repeating every {Span(interval)}" + (string.IsNullOrEmpty(duration) || duration is "P0D" or "PT0S" ? " indefinitely" : $" for {Span(duration)}");
        }

        if (V("Enabled") is "false")
        {
            text += " (trigger disabled)";
        }

        return text;
    }

    private static string Calendar(XElement t, XNamespace ns, string at)
    {
        if (t.Element(ns + "ScheduleByDay") is { } day)
        {
            var n = Int(day.Element(ns + "DaysInterval")?.Value) ?? 1;
            return (n == 1 ? "Daily" : $"Every {n} days") + $" at {at}";
        }

        if (t.Element(ns + "ScheduleByWeek") is { } week)
        {
            var n = Int(week.Element(ns + "WeeksInterval")?.Value) ?? 1;
            var days = Days(week.Element(ns + "DaysOfWeek"));
            return (n == 1 ? "Weekly" : $"Every {n} weeks") + (days.Length > 0 ? $" on {days}" : string.Empty) + $" at {at}";
        }

        if (t.Element(ns + "ScheduleByMonth") is { } month)
        {
            var days = string.Join(", ", month.Element(ns + "DaysOfMonth")?.Elements(ns + "Day").Select(d => d.Value.Trim()) ?? []);
            return $"Monthly on day {(days.Length > 0 ? days : "?")}" + Months(month.Element(ns + "Months")) + $" at {at}";
        }

        if (t.Element(ns + "ScheduleByMonthDayOfWeek") is { } mdw)
        {
            var weeks = string.Join(", ", mdw.Element(ns + "Weeks")?.Elements(ns + "Week").Select(w => w.Value.Trim() switch
            {
                "1" => "first",
                "2" => "second",
                "3" => "third",
                "4" => "fourth",
                "Last" => "last",
                var x => x,
            }) ?? []);
            return $"Monthly on the {weeks} {Days(mdw.Element(ns + "DaysOfWeek"))}" + Months(mdw.Element(ns + "Months")) + $" at {at}";
        }

        return $"On a schedule from {at}";
    }

    private static string Days(XElement? daysOfWeek)
    {
        if (daysOfWeek is null)
        {
            return string.Empty;
        }

        var names = daysOfWeek.Elements().Select(d => d.Name.LocalName).ToList();
        return names.Count == 7 ? "every day" : string.Join(", ", names.Select(n => n.Length > 3 ? n[..3] : n));
    }

    private static string Months(XElement? months)
    {
        var names = months?.Elements().Select(m => m.Name.LocalName).ToList() ?? [];
        return names.Count is 0 or 12 ? string.Empty : $" of {string.Join(", ", names.Select(n => n.Length > 3 ? n[..3] : n))}";
    }

    private static string Delay(string? delay) => string.IsNullOrEmpty(delay) || delay is "PT0S" ? string.Empty : $" after {Span(delay)}";

    /// <summary>"04:00" from a StartBoundary such as 2025-11-25T04:00:00 (wall clock of the trigger).</summary>
    private static string Clock(string? boundary) =>
        boundary is { Length: >= 16 } b && b[10] == 'T' ? b[11..16] : "?";

    private static string Date(string? boundary) =>
        boundary is { Length: >= 16 } b && b[10] == 'T' ? $"{b[..10]} {b[11..16]}" : boundary ?? "?";

    /// <summary>"PT15M" → "15 min", "P1D" → "1 day", "PT1H30M" → "1 h 30 min".</summary>
    internal static string Span(string iso)
    {
        TimeSpan span;
        try
        {
            span = XmlConvert.ToTimeSpan(iso);
        }
        catch (FormatException)
        {
            return iso;
        }

        var sb = new StringBuilder();
        void Part(int value, string unit)
        {
            if (value > 0)
            {
                sb.Append(sb.Length > 0 ? " " : string.Empty).Append(value.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(unit);
            }
        }

        Part(span.Days, span.Days == 1 ? "day" : "days");
        Part(span.Hours, "h");
        Part(span.Minutes, "min");
        Part(span.Seconds, "s");
        return sb.Length > 0 ? sb.ToString() : "0 s";
    }

    private static string Quote(string? command) =>
        command is null ? string.Empty : command.Contains(' ', StringComparison.Ordinal) && !command.StartsWith('"') ? $"\"{command}\"" : command;

    private static int? Int(string? text) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
}
