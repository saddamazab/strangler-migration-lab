using System.Text.Json;
using System.Threading.Channels;

public sealed class Upstreams(Uri legacy, Uri pricing) : IDisposable
{
    private readonly HttpClient client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(2), MaxResponseContentBufferSize = 4096
    };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true
    };

    public async Task<RateReply?> Fetch(bool extracted, int members, CancellationToken token)
    {
        var target = new Uri(extracted ? pricing : legacy, "/rates/" + members);
        try
        {
            using var response = await client.GetAsync(target, token);
            if (!response.IsSuccessStatusCode) return null;
            var value = await response.Content.ReadFromJsonAsync<RateReply>(Json, token);
            if (value?.Price is not { Currency: "SAR" } price) return null;
            if (extracted ? value.Build is not ("trial" or "aligned") : value.Build != "legacy")
                return null;
            if (price.Eligible ? price.AnnualHalalas is null or <= 0 : price.AnnualHalalas is not null)
                return null;
            return value;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            return null;
        }
    }

    public void Dispose() => client.Dispose();
}

public sealed record Sample(int Revision, int Members, Estimate Expected);

public sealed class Mirror(Upstreams upstreams, Rollout rollout) : BackgroundService
{
    private readonly Channel<Sample> work = Channel.CreateBounded<Sample>(new BoundedChannelOptions(32)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });

    public void Submit(Sample sample)
    {
        // Shadow work must never hold up a response when the queue fills.
        if (!rollout.Reserve(sample.Revision)) return;
        if (!work.Writer.TryWrite(sample)) rollout.Drop(sample.Revision);
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await foreach (var sample in work.Reader.ReadAllAsync(stop))
        {
            if (rollout.Read().Revision != sample.Revision) continue;
            var result = await upstreams.Fetch(true, sample.Members, stop);
            rollout.Compare(sample, result);
        }
    }
}
