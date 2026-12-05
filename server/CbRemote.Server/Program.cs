using System.Text.Json;
using System.Text.Json.Serialization;
using CbRemote.Server;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.PropertyNameCaseInsensitive = true;
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

var remote = builder.Configuration.GetSection("Remote").Get<RemoteOptions>() ?? new RemoteOptions();
remote.Resolve(builder.Environment.ContentRootPath);

builder.Services.AddSingleton(remote);
builder.Services.AddSingleton<ModeState>();
builder.Services.AddSingleton<SseHub>();
builder.Services.AddSingleton<EventStore>();
builder.Services.AddSingleton<SnapshotStore>();
builder.Services.AddSingleton<DiffService>();
builder.Services.AddSingleton<RiskPolicy>();
builder.Services.AddSingleton<FeedbackQueue>();
builder.Services.AddSingleton<ApprovalService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-store"
});

app.UseApiToken(remote);

HookEndpoints.Map(app);
ApiEndpoints.Map(app);

app.Lifetime.ApplicationStarted.Register(() => ConsoleBanner.Print(app, remote));
app.Run();
