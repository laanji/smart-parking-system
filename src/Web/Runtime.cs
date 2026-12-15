using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Infrastructure;

namespace Web;

public sealed record LocalSettings(string Root, bool DemoEnabled, string SensorKey);

public sealed class ChangeFeed
{
    private readonly ConcurrentDictionary<Guid, Channel<string>> subscribers = new();
    public void Publish()
    {
        var value = System.Text.Json.JsonSerializer.Serialize(new { at = DateTimeOffset.UtcNow });
        foreach (var channel in subscribers.Values) channel.Writer.TryWrite(value);
    }
    public async IAsyncEnumerable<string> Subscribe([EnumeratorCancellation] CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        subscribers[id] = channel; Publish();
        try { await foreach (var item in channel.Reader.ReadAllAsync(ct)) yield return item; }
        finally { subscribers.TryRemove(id, out _); channel.Writer.TryComplete(); }
    }
}

public sealed class StateWorker(SqlStore store, ChangeFeed feed, ILogger<StateWorker> logger) : BackgroundService
{
    private Guid serviceRun;
    public override async Task StartAsync(CancellationToken ct)
    { serviceRun=await store.BeginServiceRun(); await base.StartAsync(ct); }
    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        try { await store.EndServiceRun(serviceRun); } catch(Exception e) { logger.LogWarning(e,"Зупинку сервісу не вдалося підтвердити в БД; наступний запуск врахує перерву"); }
    }
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await store.CheckJourneyContinuity(true);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1)); var nextChecks = DateTimeOffset.MinValue;
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                await store.ServiceHeartbeat(serviceRun);
                var periodic = DateTimeOffset.UtcNow >= nextChecks;
                if (periodic) { nextChecks=DateTimeOffset.UtcNow.AddSeconds(15); await store.CheckUpcomingBookings(); await store.CheckJourneyContinuity(); await store.RefreshJourneyFunds(); await store.CheckIntervalOperations(); }
                var changed=await store.ApplyStableSignals();
                await store.ExpireDueBookings();
                await store.ExpireLeases();
                changed |= await store.ApplyStableSignals();
                if (periodic) await store.DetectOffline();
                if (changed || periodic) feed.Publish();
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogError(e, "Помилка обробки станів"); }
        }
    }
}

// Simulated devices keep sending unchanged readings even when business jobs take longer.
public sealed class DemoHeartbeatWorker(SqlStore store,IConfiguration configuration,ILogger<DemoHeartbeatWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if(!configuration.GetValue<bool>("Demo:HeartbeatEnabled"))return;
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try{await store.DemoHeartbeat();}
            catch(Exception e)when(!ct.IsCancellationRequested){logger.LogError(e,"Помилка сигналу демонстраційних пристроїв");}
        }while(await timer.WaitForNextTickAsync(ct));
    }
}

// Device acknowledgements must not wait for reports, funds checks or replacement searches.
public sealed class BarrierWorker(SqlStore store,ChangeFeed feed,IConfiguration configuration,ILogger<BarrierWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        while(await timer.WaitForNextTickAsync(ct))
        {
            try{if(await store.ProcessBarrierCommands(configuration.GetValue<bool>("Demo:Enabled")))feed.Publish();}
            catch(Exception e)when(!ct.IsCancellationRequested){logger.LogError(e,"Помилка обробки команд блокіраторів");}
        }
    }
}

public static class CurrentUser
{
    public static int Id(this HttpContext c) => int.Parse(c.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
}
