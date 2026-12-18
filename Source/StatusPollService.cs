namespace EdTouchPanel;

/// <summary>Background loop: polls Status.json and broadcasts diffs to
/// every connected tablet. Mirrors the Python server's status_poll_loop.</summary>
public sealed class StatusPollService(StatusReader status, PanelHub hub, ILogger<StatusPollService> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var state = status.ReadOnce();
                if (state is not null)
                {
                    await hub.BroadcastAsync(state);
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Error while polling Status.json");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), stoppingToken);
        }
    }
}
