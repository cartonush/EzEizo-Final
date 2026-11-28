using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace EzEizo.Desktop;

internal static class Program
{
#if ROLE_Metis
    internal const string Role = "metis";
#else
    internal const string Role = "technician";
#endif

    [STAThread]
    private static void Main(string[] args)
    {
        var smoke = args.Contains("--smoke", StringComparer.Ordinal);
        if (!smoke) ApplicationConfiguration.Initialize();
        var smokeLog = Environment.GetEnvironmentVariable("EZEIZO_SMOKE_LOG");
        if (smoke && !string.IsNullOrWhiteSpace(smokeLog))
            File.WriteAllText(smokeLog, "Resources: " + string.Join(" | ", Assembly.GetExecutingAssembly().GetManifestResourceNames()) + Environment.NewLine);
        try
        {
            var database = Environment.GetEnvironmentVariable("EZEIZO_DATA_PATH");
            if (string.IsNullOrWhiteSpace(database))
                database = Path.Combine(AppContext.BaseDirectory, "data", "EzEizo.accdb");
            database = Path.GetFullPath(database);
            using var store = new AccessStore(database);
            store.VerifyAndInitialize();
            if (smoke)
            {
                foreach (var path in new[] { "Metis.index.html", "mechanic.index.html", "firebase-sync.js", "local.firebase-firestore.js" })
                    using (var resource = EmbeddedAsset.Open(path))
                        if (resource is null) throw new InvalidOperationException("Embedded asset missing: " + path + "; found: " + string.Join(", ", EmbeddedAsset.SampleNames));
                using var test = JsonDocument.Parse("{\"status\":\"open\",\"kind\":\"smoke\"}");
                store.Save("Forms", "smoke", test.RootElement);
                if (store.Get("Forms", "smoke") is null) throw new InvalidOperationException("מסד הנתונים לא החזיר את טופס הבדיקה");
                return;
            }
            Application.Run(new DesktopWindow(store));
        }
        catch (Exception error)
        {
            if (smoke)
            {
                var log = Environment.GetEnvironmentVariable("EZEIZO_SMOKE_LOG");
                if (!string.IsNullOrWhiteSpace(log)) File.AppendAllText(log, error + Environment.NewLine);
                Console.Error.WriteLine(error);
                Environment.ExitCode = 1;
            }
            else MessageBox.Show(error.Message, "EzEizo — הפעלה נכשלה", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

internal sealed class DesktopWindow : Form
{
    private const string Origin = "https://ezeizo.local";
    private readonly AccessStore store;
    private readonly WebView2 browser = new() { Dock = DockStyle.Fill };

    public DesktopWindow(AccessStore store)
    {
        this.store = store;
        Text = Program.Role == "metis" ? "EzEizo — מטיס" : "EzEizo — טכנאי";
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Maximized;
        MinimumSize = new Size(960, 640);
        Controls.Add(browser);
        Shown += async (_, _) => await InitializeBrowser();
    }

    private async Task InitializeBrowser()
    {
        try
        {
            await browser.EnsureCoreWebView2Async();
            var core = browser.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.AddWebResourceRequestedFilter(Origin + "/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                var path = new Uri(e.Request.Uri).AbsolutePath.TrimStart('/');
                if (path.Length == 0) path = "index.html";
                if (path.Contains("..", StringComparison.Ordinal) || path.Contains('\\'))
                {
                    e.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                    return;
                }
                var stream = EmbeddedAsset.Open(path.Replace('/', '.'));
                var mime = Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8",
                    ".css" => "text/css; charset=utf-8", ".svg" => "image/svg+xml",
                    ".png" => "image/png", ".jpeg" or ".jpg" => "image/jpeg",
                    ".pdf" => "application/pdf", _ => "application/octet-stream"
                };
                e.Response = core.Environment.CreateWebResourceResponse(stream, stream == null ? 404 : 200,
                    stream == null ? "Not Found" : "OK", "Content-Type: " + mime);
            };
            core.WebMessageReceived += async (_, e) =>
            {
                // Only the embedded application origin may invoke database operations.
                if (!Uri.TryCreate(e.Source, UriKind.Absolute, out var source) || source.GetLeftPart(UriPartial.Authority) != Origin) return;
                try
                {
                    using var request = JsonDocument.Parse(e.WebMessageAsJson);
                    var message = request.RootElement;
                    var id = message.GetProperty("id").GetString();
                    var command = message.GetProperty("command").GetString();
                    var args = message.TryGetProperty("args", out var value) ? value : default;
                    if (command is not ("login" or "identity") && !store.IsAuthenticated)
                        throw new UnauthorizedAccessException("יש להתחבר לפני גישה לנתונים");
                    object? result = command switch
                    {
                        "identity" => new { role = Program.Role },
                        "list" => store.List(args.GetProperty("table").GetString()!),
                        "get" => store.Get(args.GetProperty("table").GetString()!, args.GetProperty("id").GetString()!),
                        "save" => store.Save(args.GetProperty("table").GetString()!, args.GetProperty("id").GetString()!, args.GetProperty("payload")),
                        "batch" => store.Batch(args),
                        "login" => store.Login(args.GetProperty("personalNumber").GetString()!, args.GetProperty("password").GetString()!),
                        "registerUser" => store.RegisterUser(args.GetProperty("personalNumber").GetString()!, args.GetProperty("password").GetString()!, args.TryGetProperty("email", out var email) ? email.GetString() ?? "" : ""),
                        "resetPassword" => store.ResetPassword(args.GetProperty("uid").GetString()!),
                        "changePassword" => store.ChangePassword(args.GetProperty("password").GetString()!),
                        "deleteUser" => store.DeleteUser(args.GetProperty("uid").GetString()!),
                        "logout" => store.Logout(),
                        "transition" => store.Transition(args),
                        _ => throw new InvalidOperationException("פעולה לא מוכרת")
                    };
                    core.PostWebMessageAsJson(JsonSerializer.Serialize(new { id, ok = true, result }));
                }
                catch (Exception error)
                {
                    // Do not send stack traces or connection strings into the webpage.
                    using var failed = JsonDocument.Parse(e.WebMessageAsJson);
                    var id = failed.RootElement.TryGetProperty("id", out var value) ? value.GetString() : null;
                    core.PostWebMessageAsJson(JsonSerializer.Serialize(new { id, ok = false, error = error.Message }));
                }
                await Task.CompletedTask;
            };
            core.Navigate(Origin + (Program.Role == "metis" ? "/Metis/index.html" : "/mechanic/index.html"));
        }
        catch (Exception error)
        {
            MessageBox.Show("נדרש Microsoft Edge WebView2 Runtime כדי להציג את האפליקציה.\n" + error.Message,
                "EzEizo", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }
}

internal static class EmbeddedAsset
{
    private static readonly Assembly Assembly = Assembly.GetExecutingAssembly();
    public static IEnumerable<string> SampleNames => Assembly.GetManifestResourceNames().Take(12);
    private static readonly Dictionary<string, string> Names = Assembly.GetManifestResourceNames()
        .ToDictionary(name => name.Replace('\\', '.').Replace('/', '.'), name => name, StringComparer.OrdinalIgnoreCase);

    public static Stream? Open(string relativePath)
    {
        if (!Names.TryGetValue("EzEizo.Web." + relativePath, out var actual))
            actual = Names.FirstOrDefault(entry => entry.Key.EndsWith("." + relativePath, StringComparison.OrdinalIgnoreCase)).Value;
        return actual is null ? null : Assembly.GetManifestResourceStream(actual);
    }
}
