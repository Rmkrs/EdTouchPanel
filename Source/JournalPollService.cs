namespace EdTouchPanel;

/// <summary>
/// Background loop: tails the journal log and watches NavRoute.json,
/// combines them into a straight-line nav_distance_ly, and broadcasts
/// anything that changed to every connected tablet. Kept separate from
/// StatusPollService (which only handles Status.json) since the journal
/// and NavRoute.json change on a much less frequent, event-driven basis -
/// polling them every 200ms like Status.json would be pure waste.
/// </summary>
public sealed class JournalPollService(JournalReader journal, NavRouteReader navRoute, BodyIntelTracker bodyIntel,
    PanelHub hub, ILogger<JournalPollService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var changed = journal.Poll();
                var routeChanged = navRoute.Poll();

                if (changed is not null || routeChanged)
                {
                    changed ??= new Dictionary<string, object?>();
                    changed["nav_distance_ly"] = ComputeDistanceLy(journal.StarPos, navRoute.FinalWaypoint);

                    var outgoing = new Dictionary<string, object>();
                    foreach (var (k, v) in changed) outgoing[k] = v!;
                    await hub.BroadcastAsync(outgoing);
                }

                // journal.Poll() above is what actually fed BodyIntelTracker
                // (via JournalReader's onEvent hook, synchronously, for
                // anything new this tick) - this just asks whether that
                // resulted in a real change to the CURRENT system's body
                // list worth pushing out. Deliberately its own check, not
                // folded into `changed` above: a body-intel update doesn't
                // always coincide with a scalar field changing (e.g. a
                // second Scan of an already-known body updating its reason
                // text), and vice versa.
                if (bodyIntel.TakeChanged())
                {
                    await hub.BroadcastBodiesAsync();
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Error while polling journal/NavRoute.json");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(800), stoppingToken);
        }
    }

    /// <summary>Straight-line distance in light-years between the ship's
    /// current position and a route's final waypoint - the same real
    /// number community tools compute from these same two data points.
    /// Shared (as a static method) with PanelHub, which needs the exact
    /// same calculation to answer a freshly-connected tablet's very first
    /// state message - see JournalReader.LastState's own comment for why
    /// that's necessary.</summary>
    public static double? ComputeDistanceLy(double[]? pos, (string System, double[] StarPos)? waypoint)
    {
        if (pos is null || waypoint is null) return null;

        var dx = pos[0] - waypoint.Value.StarPos[0];
        var dy = pos[1] - waypoint.Value.StarPos[1];
        var dz = pos[2] - waypoint.Value.StarPos[2];
        return Math.Round(Math.Sqrt(dx * dx + dy * dy + dz * dz), 2);
    }
}
