// .NET 8 Console/Minimal API — Camera RTSP -> Snapshot via POST
// Single EXE style, appsettings.json config
// Uses OpenCvSharp (RTSP) + Minimal API MapPost

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenCvSharp;
using System.Text;

#region Options

public sealed class AppOptions
{
    public int HttpPort { get; set; } = 5010;
}

public sealed class CameraOptions
{
    public string RtspUrl { get; set; } =
        "rtsp://admin:Sanash2012@10.8.197.55:554/Streaming/Channels/102";

    public int OpenRetryDelayMs { get; set; } = 1500;
    public int ReadSleepMs { get; set; } = 5;
    public string SaveDir { get; set; } = "snapshots";
    public string FileNamePattern { get; set; } = "shot_{TAG}_{TS:yyyyMMdd_HHmmss}.jpg";
}

#endregion

#region Camera stream service

public sealed class CameraStreamService : BackgroundService, IDisposable
{
    private readonly ILogger<CameraStreamService> _log;
    private readonly CameraOptions _opt;

    private VideoCapture? _cap;
    private readonly object _frameLock = new();
    private Mat? _latestFrame;

    public CameraStreamService(ILogger<CameraStreamService> log, IOptions<CameraOptions> opt)
    {
        _log = log;
        _opt = opt.Value;
        Directory.CreateDirectory(_opt.SaveDir);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _cap?.Dispose();
                _cap = new VideoCapture(_opt.RtspUrl, VideoCaptureAPIs.FFMPEG);

                // Limiter le buffering pour réduire la latence
                _cap.Set(VideoCaptureProperties.BufferSize, 1);

                if (!_cap.IsOpened())
                {
                    _log.LogWarning("OpenCV: échec ouverture RTSP. Retry dans {ms} ms", _opt.OpenRetryDelayMs);
                    await Task.Delay(_opt.OpenRetryDelayMs, stoppingToken);
                    continue;
                }

                _log.LogInformation("OpenCV RTSP ouvert: {url}", _opt.RtspUrl);

                using var frame = new Mat();
                int consecutiveErrors = 0;

                while (!stoppingToken.IsCancellationRequested)
                {
                    bool ok = _cap.Read(frame);
                    if (!ok || frame.Empty())
                    {
                        consecutiveErrors++;
                        if (consecutiveErrors >= 50)
                            throw new IOException("Camera read stalled");

                        await Task.Delay(_opt.ReadSleepMs, stoppingToken);
                        continue;
                    }

                    consecutiveErrors = 0;

                    Mat clone = frame.Clone();
                    lock (_frameLock)
                    {
                        _latestFrame?.Dispose();
                        _latestFrame = clone;
                    }

                    await Task.Delay(_opt.ReadSleepMs, stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "OpenCV loop error; reconnect dans {ms} ms", _opt.OpenRetryDelayMs);
                try { await Task.Delay(_opt.OpenRetryDelayMs, stoppingToken); } catch { }
            }
        }
    }

    public string TakeSnapshot(string tag)
    {
        Mat? frame;
        lock (_frameLock)
        {
            frame = _latestFrame?.Clone();
        }

        if (frame is null || frame.Empty())
            throw new InvalidOperationException("Aucune frame caméra disponible pour l'instant.");

        var now = DateTime.Now;
        var fileName = _opt.FileNamePattern
            .Replace("{TAG}", SanitizeTag(tag))
            .Replace("{TS:yyyyMMdd_HHmmss}", now.ToString("yyyyMMdd_HHmmss"));

        var path = Path.Combine(_opt.SaveDir, fileName);

        using (frame)
        {
            if (!Cv2.ImWrite(path, frame))
                throw new InvalidOperationException("Échec sauvegarde snapshot.");
        }

        _log.LogInformation("[CAMERA] Snapshot sauvegardé {path}", path);
        return path;
    }

    private static string SanitizeTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return "NOTAG";
        var sb = new StringBuilder(tag.Length);
        foreach (var c in tag)
        {
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        lock (_frameLock)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
        }
        _cap?.Dispose();
    }
}

#endregion

#region DTOs

public record SnapshotRequest(string? Tag);

#endregion

#region Program

public class Program
{
    public static async Task Main(string[] args)
    {
        // Même tuning OpenCV/FFMPEG que ton app principale
        Environment.SetEnvironmentVariable(
            "OPENCV_FFMPEG_CAPTURE_OPTIONS",
            string.Join('|', new[]
            {
                "rtsp_transport;tcp",
                "stimeout;5000000",
                "max_delay;5000000",
                "buffer_size;10485760",
                "reorder_queue_size;0",
                "analyzeduration;0",
                "probesize;32768"
            })
        );

        // Chargement config (appsettings.json + env)
        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration
               .SetBasePath(AppContext.BaseDirectory)
               .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
               .AddEnvironmentVariables();

        // Options
        builder.Services.Configure<AppOptions>(builder.Configuration.GetSection("App"));
        builder.Services.Configure<CameraOptions>(builder.Configuration.GetSection("Camera"));

        // Services
        builder.Services.AddSingleton<CameraStreamService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CameraStreamService>());

        // Logging
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss ";
        });
        builder.Logging.SetMinimumLevel(LogLevel.Information);

        var app = builder.Build();

        // HTTP port (comme ton App:HttpPort)
        var appOpt = app.Services.GetRequiredService<IOptions<AppOptions>>().Value;
        var httpPort = appOpt.HttpPort <= 0 ? 5010 : appOpt.HttpPort;
        app.Urls.Clear();
        app.Urls.Add($"http://0.0.0.0:{httpPort}");

        // Endpoints

        // Healthcheck
        app.MapGet("/", () => Results.Json(new
        {
            message = "Camera Snapshot API",
            endpoints = new[] { "/snapshot" }
        }));

        // POST /snapshot  { "tag": "RFID_HEX" }
        app.MapPost("/snapshot", async (HttpContext ctx, CameraStreamService cam, ILogger<Program> log) =>
        {
            SnapshotRequest? req;
            try
            {
                req = await ctx.Request.ReadFromJsonAsync<SnapshotRequest>();
            }
            catch
            {
                return Results.BadRequest(new { error = "Invalid JSON body" });
            }

            var tag = req?.Tag ?? "NOTAG";

            try
            {
                var path = cam.TakeSnapshot(tag);
                return Results.Json(new
                {
                    tag,
                    path = Path.GetFullPath(path),
                    fileName = Path.GetFileName(path),
                    ts = DateTime.UtcNow
                });
            }
            catch (InvalidOperationException ex)
            {
                log.LogWarning(ex, "Snapshot impossible (pas encore de frame).");
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Erreur snapshot.");
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
        });

        Console.WriteLine("Camera RTSP -> Snapshot API");
        Console.WriteLine($"HTTP API : http://localhost:{httpPort}");
        Console.WriteLine("Endpoints :");
        Console.WriteLine("  GET  /");
        Console.WriteLine("  POST /snapshot  { \"tag\": \"XXXXX\" }");
        Console.WriteLine("Ctrl+C pour quitter.");

        await app.RunAsync();
    }
}

#endregion
