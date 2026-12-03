using System.Net.Http;
using System.Text.Json;
using GubalLibrary;

namespace GubalDesktop;

internal sealed class DesktopUsage(DesktopStore store, Func<string?> gameVersion) : IDisposable
{
    private readonly CancellationTokenSource cancellation = new();
    private readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly UsageOutbox outbox = store.Outbox;
    private Task sending = Task.CompletedTask;

    public async Task RecordAsync(UsageSnapshot snapshot, bool send = true)
    {
        try
        {
            var path = Path.Combine(store.Root, "usage.json");
            var identity = File.Exists(path)
                ? JsonSerializer.Deserialize<Identity>(File.ReadAllText(path)) ?? new()
                : new Identity();
            identity = new(identity.InstallationId == Guid.Empty ? Guid.NewGuid() : identity.InstallationId,
                checked(identity.Sequence + 1));
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(identity));
            File.Move(path + ".tmp", path, overwrite: true);
            var report = UsageReport.Create(identity.InstallationId, identity.Sequence,
                typeof(DesktopUsage).Assembly.GetName().Version!.ToString(), snapshot, "desktop",
                PackVersion.ReadForReporting(gameVersion));
            await outbox.EnqueueAsync(report, deferred: !send);
            if (send) Flush();
        }
        catch (Exception error)
        {
            store.Warning("Could not save the Desktop usage report. {Error}", error);
        }
    }

    public void Flush()
    {
        if (!sending.IsCompleted) return;
        var cancel = cancellation.Token;
        sending = Task.Run(async () =>
        {
            try
            {
                await outbox.SendAsync(client, UsageReporter.Endpoint, cancel,
                    message => store.Information(message));
            }
            catch (Exception error)
            {
                if (!cancel.IsCancellationRequested)
                    store.Warning("Could not send the Desktop usage reports. {Error}", error);
            }
        });
    }

    public void Dispose()
    {
        cancellation.Cancel();
        client.Dispose();
        cancellation.Dispose();
    }

    private sealed record Identity(Guid InstallationId = default, long Sequence = 0);
}
