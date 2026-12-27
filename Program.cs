var builder = WebApplication.CreateBuilder(args);
string role = Environment.GetEnvironmentVariable("APP_ROLE") ?? "edge";
int port = role switch
{
    "edge" => 4410, "legacy" => 4411, "pricing" => 4412,
    _ => throw new ArgumentException("APP_ROLE must be edge, legacy or pricing.")
};
if (string.IsNullOrEmpty(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://127.0.0.1:" + port);

if (role == "edge")
{
    builder.Services.AddSingleton<Rollout>();
    builder.Services.AddSingleton(_ => new Upstreams(
        new Uri(Environment.GetEnvironmentVariable("LEGACY_URL") ?? "http://127.0.0.1:4411"),
        new Uri(Environment.GetEnvironmentVariable("PRICING_URL") ?? "http://127.0.0.1:4412")));
    builder.Services.AddSingleton<Mirror>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<Mirror>());
}

var app = builder.Build();
app.MapGet("/health", () => Results.Ok(new {role}));
if (role == "legacy") app.MapGet("/rates/{members:int}", Rates.Legacy);
if (role == "pricing")
{
    var build = Environment.GetEnvironmentVariable("PRICING_BUILD") ?? "trial";
    if (build is not ("trial" or "aligned")) throw new ArgumentException("Invalid PRICING_BUILD.");
    app.MapGet("/rates/{members:int}", (int members) => Rates.Extracted(members, build));
}
if (role == "edge")
{
    app.MapGet("/rollout", (Rollout rollout) => rollout.Status());
    app.MapPut("/rollout/{mode}", (string mode, int expected, int percent, Rollout rollout)
        => rollout.Change(expected, mode, percent));
    app.MapGet("/estimate/{members:int}", EstimateGroup);
}

await app.RunAsync();

static async Task<IResult> EstimateGroup(int members, HttpContext http, Rollout rollout,
    Upstreams upstreams, Mirror mirror, CancellationToken token)
{
    string group = http.Request.Headers["X-Demo-Group"].ToString();
    if (members is < 1 or > 500 || group.Length is < 1 or > 32 ||
        group.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
        return Results.BadRequest(new { error = "Supply a synthetic group key and 1 to 500 members." });

    var plan = rollout.Read();
    int bucket = Rollout.Bucket(group);
    http.Response.Headers.CacheControl = "no-store";
    http.Response.Headers["X-Bucket"] = bucket.ToString();
    http.Response.Headers["X-Revision"] = plan.Revision.ToString();
    if (plan.Mode == "canary" && bucket < plan.Percent)
    {
        var candidate = await upstreams.Fetch(true, members, token);
        if (candidate != null && candidate.Build == plan.ApprovedBuild)
        {
            http.Response.Headers["X-Served-By"] = "pricing";
            return Results.Ok(candidate.Price);
        }
        http.Response.Headers["X-Fallback"] = candidate == null ? "unavailable" : "build-changed";
        rollout.Fallback(plan.Revision);
    }

    var original = await upstreams.Fetch(false, members, token);
    if (original == null) return Results.Problem("No trusted estimate available.", statusCode: 503);
    if (plan.Mode == "shadow") mirror.Submit(new(plan.Revision, members, original.Price));
    http.Response.Headers["X-Served-By"] = "legacy";
    return Results.Ok(original.Price);
}
