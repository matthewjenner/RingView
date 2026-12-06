using System.Globalization;
using System.Text.Json.Nodes;
using RingView.Core;
using RingView.Core.Diagnostics;
using RingView.Core.Ring;
using RingView.Core.Settings;
using RingView.Core.Streaming;
using RingView.Media;
using RingView.Media.Audio;
using RingView.Platform;
using RingView.Ring;

namespace RingView.Smoke;

/// <summary>
/// How fresh Ring's battery numbers are: polls the device list and each battery camera's health
/// record, idle for the first half of the run and with the camera live for the second half.
/// Prints battery values, report times and field names only, never ids, names or network names.
/// </summary>
internal static class BatteryProbe
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(20);

    /// <param name="goLive">Live view on the first battery camera for the second half of the run.</param>
    /// <param name="changesOnly">Print a line only when a value or report time changes.</param>
    public static async Task<int> RunAsync(TimeSpan duration, bool goLive = true, bool changesOnly = false)
    {
        var paths = AppPaths.ForCurrentUser();
        using var loop = new CoreLoop();
        using var http = new HttpClient();
        var redactor = new SecretRedactor();
        var log = new DiagLog(new QuietSink(), redactor);
        using var media = new MediaRouter(new AudioMixer());
        var connector = new CapturingConnector(new RingConnector(http, media, TimeProvider.System));
        WallController controller = null!;

        // Settings live in memory only. Wired cameras are hidden right after connecting, so the
        // only live stream is the probed battery camera's.
        await loop.InvokeAsync(async () =>
        {
            controller = new WallController(connector, new RingSignIn(http, redactor), new DpapiTokenVault(paths.Token),
                new MemorySettings(), TimeProvider.System, log, new WallOptions());
            await controller.InitAsync();
            foreach (CameraInfo camera in controller.Cameras.Where(c => !c.HasBattery))
                await controller.SetCameraSettingsAsync(camera.Id, new CameraSettingsPatch(Hidden: true));
        });
        RingConnection ring = connector.Connection ?? throw new InvalidOperationException("not connected");
        List<CameraInfo> battery = [.. controller.Cameras.Where(c => c.HasBattery && !c.IsOffline)];
        Console.WriteLine($"battery cameras online: {battery.Count}");
        if (battery.Count == 0)
            return 1;

        bool printedKeys = false;
        DateTime start = DateTime.UtcNow, live = start + duration / 2, end = start + duration;
        bool wentLive = false;
        var lastLine = new Dictionary<int, string>();
        while (DateTime.UtcNow < end)
        {
            if (goLive && !wentLive && DateTime.UtcNow >= live)
            {
                wentLive = true;
                Console.WriteLine("-- going live on battery camera #0 --");
                await loop.InvokeAsync(() => controller.GoLiveAsync(battery[0].Id));
            }
            JsonObject devices = await ring.GetClientsApiAsync("ring_devices", CancellationToken.None);
            for (int i = 0; i < battery.Count; i++)
            {
                JsonObject? device = Find(devices, battery[i].Id);
                JsonObject health = (await ring.GetClientsApiAsync($"doorbots/{battery[i].Id}/health", CancellationToken.None))["device_health"] as JsonObject ?? [];
                if (!printedKeys)
                {
                    Console.WriteLine($"  device keys: {Keys(device)}");
                    Console.WriteLine($"  device.health keys: {Keys(device?["health"] as JsonObject)}");
                    Console.WriteLine($"  health endpoint keys: {Keys(health)}");
                }
                string Time(JsonNode? n) => n?.ToString() ?? "-";
                string line = string.Create(CultureInfo.InvariantCulture,
                    $"#{i}{(wentLive && i == 0 ? " LIVE" : "")}: devices battery_life={Time(device?["battery_life"])} " +
                    $"health.battery_percentage={Time(device?["health"]?["battery_percentage"])} " +
                    $"health.battery_voltage={Time(device?["health"]?["battery_voltage"])} " +
                    $"health.last_update_time={Time(device?["health"]?["last_update_time"])} " +
                    $"health.status_time={Time(device?["health"]?["status_time"])} | health endpoint: " +
                    $"battery_percentage={Time(health["battery_percentage"])} voltage={Time(health["battery_voltage"])} " +
                    $"updated_at={Time(health["updated_at"])}");
                if (!changesOnly || lastLine.GetValueOrDefault(i) != line)
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:HH:mm:ss} {line}"));
                lastLine[i] = line;
            }
            printedKeys = true;
            await Task.Delay(Poll);
        }
        await loop.InvokeAsync(() =>
        {
            controller.Dispose();
            return Task.CompletedTask;
        });
        return 0;
    }

    private static string Keys(JsonObject? o) => o is null ? "-" : string.Join(", ", o.Select(p => p.Key).Order());

    private static JsonObject? Find(JsonObject devices, long id) =>
        new[] { "doorbots", "stickup_cams", "authorized_doorbots" }
            .SelectMany(k => devices[k] as JsonArray ?? [])
            .OfType<JsonObject>()
            .FirstOrDefault(d => (long?)d["id"] == id);

    private sealed class CapturingConnector(RingConnector inner) : IRingConnector
    {
        public RingConnection? Connection { get; private set; }

        public IRingConnection Connect(string refreshToken)
        {
            IRingConnection connection = inner.Connect(refreshToken);
            Connection = connection as RingConnection;
            return connection;
        }
    }

    /// <summary>Settings in memory only (the app's file is untouched).</summary>
    private sealed class MemorySettings : ISettingsFile
    {
        private string? _json;

        public Task<string?> ReadAsync() => Task.FromResult(_json);

        public Task WriteAsync(string json)
        {
            _json = json;
            return Task.CompletedTask;
        }
    }

    private sealed class QuietSink : IDiagSink
    {
        public void Write(DiagLevel level, string scope, string message)
        {
        }
    }
}
