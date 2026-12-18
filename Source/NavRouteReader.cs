using System.Text.Json;

namespace EdTouchPanel;

/// <summary>
/// Reads Elite Dangerous's NavRoute.json (written to the same folder as
/// Status.json whenever you plot a route on the galaxy map) and exposes
/// just the final waypoint - system name and StarPos - which is all
/// JournalPollService needs to compute a straight-line distance to your
/// plotted destination. Doesn't track intermediate waypoints; ED already
/// gives us the authoritative "jumps remaining" via the journal's
/// FSDTarget event (see JournalReader), so this file is only useful here
/// for its StarPos data.
///
/// Reference: https://elite-journal.readthedocs.io/en/latest/Travel.html
/// </summary>
public sealed class NavRouteReader
{
    private readonly string _path;
    private DateTime _lastWriteUtc = DateTime.MinValue;

    public NavRouteReader(string folder)
    {
        _path = Path.Combine(folder, "NavRoute.json");
    }

    public (string System, double[] StarPos)? FinalWaypoint { get; private set; }

    /// <summary>Returns true if FinalWaypoint changed (including becoming
    /// null, e.g. the route was cleared) since the last call.</summary>
    public bool Poll()
    {
        FileInfo info;
        try
        {
            info = new FileInfo(_path);
        }
        catch (IOException) { return false; }

        if (!info.Exists)
        {
            var changed = FinalWaypoint is not null;
            FinalWaypoint = null;
            return changed;
        }

        if (info.LastWriteTimeUtc == _lastWriteUtc) return false;

        string raw;
        try { raw = File.ReadAllText(_path); }
        catch (IOException) { return false; }

        JsonDocument doc;
        try { doc = JsonDocument.Parse(raw); }
        catch (JsonException) { return false; }

        using (doc)
        {
            _lastWriteUtc = info.LastWriteTimeUtc;
            var previous = FinalWaypoint;

            if (doc.RootElement.TryGetProperty("Route", out var route) &&
                route.ValueKind == JsonValueKind.Array && route.GetArrayLength() > 0)
            {
                var last = route[route.GetArrayLength() - 1];
                var system = last.TryGetProperty("StarSystem", out var sEl) ? sEl.GetString() : null;
                double[]? pos = null;
                if (last.TryGetProperty("StarPos", out var pEl) && pEl.ValueKind == JsonValueKind.Array)
                    pos = pEl.EnumerateArray().Select(e => e.GetDouble()).ToArray();

                FinalWaypoint = system is not null && pos is not null ? (system, pos) : null;
            }
            else
            {
                FinalWaypoint = null;
            }

            return previous?.System != FinalWaypoint?.System ||
                   !SequenceEqualOrBothNull(previous?.StarPos, FinalWaypoint?.StarPos);
        }
    }

    private static bool SequenceEqualOrBothNull(double[]? a, double[]? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return a.SequenceEqual(b);
    }
}
