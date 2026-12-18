using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using EdTouchPanel;
using EdTouchPanel.Models;
using EdTouchPanel.VJoy;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});

// config.json deliberately does NOT live next to the exe (AppContext.BaseDirectory,
// i.e. bin/Debug/net10.0 or bin/Release/net10.0/...) any more - that folder is
// exactly the kind of thing a "Clean Solution", switching build configurations,
// or just deleting bin/obj to unstick a broken build treats as disposable, and
// wiping it silently destroyed a real customized layout with no way back (no
// git history, no other copy - lesson learned the hard way). %LOCALAPPDATA% is
// the standard Windows location for exactly this kind of per-user app data:
// it's completely outside the project/build folder, so nothing short of
// deliberately deleting it there can touch it - not a rebuild, not even
// deleting and re-cloning the whole repo.
var configDir = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EdTouchPanel");
var configPath = Path.Combine(configDir, "config.json");
var examplePath = Path.Combine(AppContext.BaseDirectory, "config.example.json");

// config.json is created ONCE, the first time the app runs somewhere that
// doesn't already have one at its (now permanent, see above) %LOCALAPPDATA%
// location - never again after that. Every update to this app ships (and
// overwrites) config.example.json, but never config.json itself, specifically
// so pulling in a new build can never clobber your own layout/bindings:
// config.json is yours from the moment it first gets created, permanently,
// regardless of how many times you rebuild or replace the rest of the app's
// files afterward.
if (!File.Exists(configPath))
{
    Directory.CreateDirectory(configDir);

    // One-time migration for anyone upgrading from a version that kept
    // config.json next to the exe: if there's one sitting there from before,
    // bring it along rather than silently starting over from the example -
    // it's still whatever you last had, good or bad, and better preserved
    // than guessed-around. Deliberately COPIED, not moved - the old file is
    // left in place, untouched, as a harmless extra safety net, even though
    // nothing reads it again after this.
    var oldConfigPath = Path.Combine(AppContext.BaseDirectory, "config.json");
    if (File.Exists(oldConfigPath))
    {
        File.Copy(oldConfigPath, configPath);
        Console.WriteLine($"Found an old config.json next to the exe at {oldConfigPath} - " +
                           $"copied it to its new permanent home at {configPath}. " +
                           $"The old copy at {oldConfigPath} is left in place untouched (nothing " +
                           "reads it again from here on - it's just a spare), and this app now " +
                           "only ever reads/writes the new location. Double-check your layout " +
                           "still looks right.");
    }
    else
    {
        if (!File.Exists(examplePath))
            throw new InvalidOperationException(
                $"Neither {configPath} nor {examplePath} exists - can't start without one of them.");

        File.Copy(examplePath, configPath);
        Console.WriteLine($"No config.json found - created one from config.example.json at {configPath}.");
    }
}

var appConfig = JsonSerializer.Deserialize<AppConfig>(
    File.ReadAllText(configPath),
    new JsonSerializerOptions(JsonSerializerDefaults.Web))
    ?? throw new InvalidOperationException($"Could not load {configPath}");

// The journal and NavRoute.json always live in the same folder as
// Status.json, so we derive one save-game folder from whichever
// Status.json path is in play (configured, or the usual default) rather
// than needing a second config entry for it.
var statusPath = appConfig.StatusJsonPath ?? StatusReader.FindDefaultStatusPath();
var edSaveFolder = Path.GetDirectoryName(statusPath) ?? statusPath;

// Same permanent %LOCALAPPDATA% folder config.json lives in (see the big
// comment above) - body_intel.json is its own file rather than living
// inside config.json because it's fundamentally different data: config.json
// is "how your panel is laid out", hand-editable, replaced wholesale on
// every save; this is an accumulating record of what you've discovered,
// touched only by journal events and an explicit reset (see
// BodyIntelTracker), never by the layout editor.
var bodyIntelPath = Path.Combine(configDir, "body_intel.json");

builder.Services.AddSingleton(appConfig);
builder.Services.AddSingleton<VJoyBridge>();
builder.Services.AddSingleton(sp => new StatusReader(
    appConfig.StatusJsonPath,
    sp.GetRequiredService<ILogger<StatusReader>>()));
builder.Services.AddSingleton(sp => new BodyIntelTracker(
    bodyIntelPath,
    sp.GetRequiredService<ILogger<BodyIntelTracker>>()));
builder.Services.AddSingleton(sp => new JournalReader(
    edSaveFolder,
    sp.GetRequiredService<ILogger<JournalReader>>(),
    sp.GetRequiredService<BodyIntelTracker>().HandleEvent));
builder.Services.AddSingleton(sp => new NavRouteReader(edSaveFolder));
builder.Services.AddSingleton(sp => new PanelHub(
    sp.GetRequiredService<AppConfig>(),
    sp.GetRequiredService<VJoyBridge>(),
    sp.GetRequiredService<StatusReader>(),
    sp.GetRequiredService<JournalReader>(),
    sp.GetRequiredService<NavRouteReader>(),
    sp.GetRequiredService<BodyIntelTracker>(),
    sp.GetRequiredService<ILogger<PanelHub>>(),
    configPath));
builder.Services.AddSingleton<EdBindingsChecker>();
builder.Services.AddHostedService<StatusPollService>();
builder.Services.AddHostedService<JournalPollService>();

var port = appConfig.Server.Port;
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var app = builder.Build();

app.UseWebSockets();
app.UseDefaultFiles();
app.UseStaticFiles();

app.Map("/ws", async (HttpContext context, PanelHub hub) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    await hub.HandleConnectionAsync(socket, context.RequestAborted);
});

// ---- Edit Layout API ----
// Everything here is local-network-only, same trust boundary as the panel
// itself. /api/bindings-check never writes anything - see EdBindingsChecker.

app.MapGet("/api/config", (PanelHub hub) => Results.Json(hub.CurrentConfig,
    new JsonSerializerOptions(JsonSerializerDefaults.Web)));

// Lets the add/edit control form populate its "vJoy button" dropdown from
// the joystick's own actual configured button count, instead of a
// hardcoded guess that silently goes stale the moment vJoyConf's "Number
// of Buttons" is changed.
app.MapGet("/api/vjoy-info", (VJoyBridge vjoy) => Results.Json(
    new VJoyInfo { ButtonCount = vjoy.ButtonCount, Mock = vjoy.Mock },
    new JsonSerializerOptions(JsonSerializerDefaults.Web)));

app.MapPost("/api/config", async (HttpContext context, PanelHub hub) =>
{
    LayoutUpdate? update;
    try
    {
        update = await JsonSerializer.DeserializeAsync<LayoutUpdate>(
            context.Request.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
    catch (JsonException)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { ok = false, error = "Malformed JSON." });
        return;
    }
    if (update is null)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { ok = false, error = "Expected a grid + controls layout." });
        return;
    }

    var (ok, error) = await hub.TryUpdateLayoutAsync(update);
    if (!ok)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { ok = false, error });
        return;
    }
    await context.Response.WriteAsJsonAsync(new { ok = true });
});

// POST (not GET) because the Edit Layout UI checks whatever you're currently
// editing - including unsaved additions - not just what's already on disk.
app.MapPost("/api/bindings-check", async (HttpContext context, PanelHub hub, EdBindingsChecker checker) =>
{
    List<ControlDef>? controls;
    try
    {
        controls = await JsonSerializer.DeserializeAsync<List<ControlDef>>(
            context.Request.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
    catch (JsonException)
    {
        controls = null;
    }
    controls ??= hub.CurrentConfig.Controls;
    return Results.Json(checker.Check(controls), new JsonSerializerOptions(JsonSerializerDefaults.Web));
});

var vjoy = app.Services.GetRequiredService<VJoyBridge>();
var ip = GuessLanIp();
Console.WriteLine(new string('=', 60));
Console.WriteLine("  ED Touch Panel running.");
Console.WriteLine($"  On your tablet's browser, open:   http://{ip}:{port}");
Console.WriteLine($"  vJoy mode: {(vjoy.Mock ? "MOCK (no vJoy device found)" : "LIVE")}");
Console.WriteLine(new string('=', 60));

app.Run();

static string GuessLanIp()
{
    try
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect("8.8.8.8", 80);
        return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "127.0.0.1";
    }
    catch
    {
        return "127.0.0.1";
    }
}

/// <summary>Body shape for GET /api/vjoy-info.</summary>
public sealed class VJoyInfo
{
    [System.Text.Json.Serialization.JsonPropertyName("button_count")]
    public int ButtonCount { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("mock")]
    public bool Mock { get; set; }
}
