// Local web frontend. Usage: ilforge [--demo] [--no-browser] [--port N] [file.dll ...]
using System.Collections.Concurrent;
using System.Diagnostics;
using Ilforge.Core;
using Ilforge.Engine;
using Ilforge.Web;

bool demo = false, browser = true;
int port = 5151;
var files = new List<string>();
for (int i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--demo": demo = true; break;
        case "--no-browser": browser = false; break;
        case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out port): i++; break;
        default: files.Add(args[i]); break;
    }

IEngine engine = demo ? new DemoEngine() : new Engine();
var modules = new ConcurrentDictionary<int, IModule>();
var startupErrors = new List<string>();
int nextId = 0;
int Add(IModule m) { var id = Interlocked.Increment(ref nextId); modules[id] = m; return id; }

if (demo) Add(engine.Open("demo"));
else foreach (var f in files)
    try { Add(engine.Open(Path.GetFullPath(f))); }
    catch (Exception e) { startupErrors.Add($"{Path.GetFileName(f)}: {e.Message}"); }

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenLocalhost(port);
    k.Limits.MaxRequestBodySize = 512L * 1024 * 1024;
});
var app = builder.Build();

// Only this machine, and only our own page. The Host check stops DNS rebinding, and the
// custom header stops other websites from calling the API.
app.Use(async (ctx, next) =>
{
    bool local = ctx.Request.Host.Host is "localhost" or "127.0.0.1" or "[::1]";
    bool ours = !ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Headers.ContainsKey("X-Ilforge");
    if (!local || !ours) { ctx.Response.StatusCode = 403; return; }
    try { await next(); }
    catch (Exception e) when (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = e switch
        {
            NotImplementedException => 501,
            ArgumentException or BadImageFormatException => 400,
            KeyNotFoundException => 404,
            _ => 500,
        };
        await ctx.Response.WriteAsJsonAsync(new { error = e.Message });
    }
});

foreach (var (route, file, type) in new[]
{
    ("/", "index.html", "text/html; charset=utf-8"),
    ("/app.js", "app.js", "text/javascript; charset=utf-8"),
    ("/style.css", "style.css", "text/css; charset=utf-8"),
})
    app.MapGet(route, () => Results.Stream(typeof(DemoEngine).Assembly.GetManifestResourceStream(file)!, type));

IModule Get(int id) => modules.TryGetValue(id, out var m) ? m : throw new KeyNotFoundException("That assembly is no longer open.");
object Describe(int id) { var m = Get(id); return new { id, info = m.Info, types = m.GetTypes() }; }

app.MapGet("/api/modules", () => new { demo, errors = startupErrors, modules = modules.Keys.Order().Select(Describe) });

app.MapPost("/api/open", async (HttpRequest req, string name) =>
{
    var dir = Directory.CreateTempSubdirectory("ilforge").FullName;
    var path = Path.Combine(dir, Path.GetFileName(name));
    await using (var f = File.Create(path)) await req.Body.CopyToAsync(f);
    return Results.Ok(Describe(Add(engine.Open(path))));
});

var api = app.MapGroup("/api/modules/{id:int}");
api.MapDelete("", (int id) => { modules.TryRemove(id, out _); });
api.MapGet("/il/{token}", (int id, uint token) => Get(id).GetIL(token));
api.MapGet("/csharp/{token}", (int id, uint token) => new { text = Get(id).Decompile(token) });
api.MapGet("/strings", (int id, string q) => Get(id).FindStrings(q));
api.MapGet("/refs/{token}", (int id, uint token) => Get(id).FindReferences(token));
api.MapPost("/patch/{token}", (int id, uint token, Patch p) => Get(id).PatchInstruction(token, p.Index, p.OpCode, p.Operand));
api.MapPost("/body/{token}", (int id, uint token, Body b) => Get(id).ReplaceBody(token, b.Text));
api.MapGet("/save", (int id) =>
{
    var ms = new MemoryStream();
    Get(id).Save(ms);
    return Results.Bytes(ms.ToArray(), "application/octet-stream");
});

try { await app.StartAsync(); }
catch (IOException) { Console.Error.WriteLine($"Port {port} is busy. Try --port {port + 1}."); return 1; }

var url = $"http://localhost:{port}";
Console.WriteLine($"ilforge is running at {url}  (Ctrl+C to stop)");
if (browser)
    try { Process.Start(new ProcessStartInfo("xdg-open", url) { RedirectStandardError = true }); }
    catch { /* no browser opener; the URL is printed above */ }
await app.WaitForShutdownAsync();
return 0;

record Patch(int Index, string OpCode, string Operand);
record Body(string Text);
