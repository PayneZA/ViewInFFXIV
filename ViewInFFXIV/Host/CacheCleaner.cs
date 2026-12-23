using ViewInFFXIV.Shared;

namespace ViewInFFXIV.Host;

/// <summary>
/// Empties the browser cache on request: through the helper while it runs (it may have a browser open), else straight
/// on disk. Sign-ins and site settings stay.
/// </summary>
public sealed class CacheCleaner(Plugin plugin)
{
    // A clear waits its turn behind a browser that is starting, which can take a minute and a half.
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    private Task? onDisk;
    private string? request;
    private DateTime deadline;

    public bool Busy => onDisk != null || request != null;

    /// <param name="partyOnly">Only the watch party's browser (w2g), not the ones for Twitch and video links.</param>
    public void Clear(bool partyOnly)
    {
        if (Busy)
            return;

        var root = Plugin.PluginInterface.GetPluginConfigDirectory();
        if (plugin.Host is { HostEnabled: true, HelperAlive: true })
        {
            request = Guid.NewGuid().ToString("N");
            deadline = DateTime.UtcNow + Timeout;
            plugin.Host.Send(HostCommand.Managed(ManagedOps.ClearCache, root, partyOnly ? ManagedOps.CacheParty : ManagedOps.CacheAll, request));
            return;
        }

        string[] uses = partyOnly ? [BrowserProfiles.Party, BrowserProfiles.Player] : [BrowserProfiles.Party, BrowserProfiles.Player, BrowserProfiles.Twitch, BrowserProfiles.Link];
        onDisk = Task.Run(() =>
        {
            foreach (var profile in uses.SelectMany(use => BrowserProfiles.Existing(root, use)))
                BrowserProfiles.ClearCache(profile);
        });
    }

    public void Tick()
    {
        if (onDisk is { IsCompleted: true } done)
        {
            onDisk = null;
            Report(done.Exception?.InnerException?.Message);
        }
        else if (request != null)
        {
            var result = plugin.Host.Status.CacheClear;
            if (result.Request == request)
                Finish(result.Error);
            else if (!plugin.Host.HostEnabled || DateTime.UtcNow > deadline)
                Finish("The browser closed or didn't answer. Try again.");
        }
    }

    private void Finish(string? error)
    {
        request = null;
        Report(error);
    }

    private static void Report(string? error)
    {
        if (error == null)
            Notify.Success("Browser cache cleared");
        else
            Notify.Error("Couldn't clear the whole browser cache", error);
    }
}
