using System.IO;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using NamakeKaigi.Models;

namespace NamakeKaigi.Services.Remote;

/// <summary>
/// スマホのブラウザ向けの小さなWebサーバー。ページ(/)と、状態(/api/state)・発言の送信(/api/send)を配る。
/// すべての入口で合言葉を確かめる。会議の中身は IRemoteHost 越しにだけ触る。
/// </summary>
public sealed class RemoteServer : IAsyncDisposable
{
    private readonly RemoteSettings _settings;
    private readonly string _token;
    private readonly IRemoteHost _host;
    private readonly IPAddress _address;
    private WebApplication? _app;

    /// <summary>サーバーを用意する(起動は StartAsync)。</summary>
    /// <param name="settings">リモートの設定</param>
    /// <param name="token">合言葉(空は不可)</param>
    /// <param name="address">待ち受けるアドレス</param>
    /// <param name="host">会議の窓口</param>
    public RemoteServer(RemoteSettings settings, string token, IPAddress address, IRemoteHost host)
    {
        if (string.IsNullOrEmpty(token)) throw new ArgumentException("合言葉が空です", nameof(token));
        _settings = settings;
        _token = token;
        _address = address;
        _host = host;
    }

    /// <summary>実際に待ち受けているポート番号(起動後)。</summary>
    public int Port { get; private set; }

    /// <summary>スマホで開くURL(合言葉つき)。</summary>
    public string Url => $"http://{_address}:{Port}/?t={_token}";

    /// <summary>サーバーを起動する。</summary>
    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(_address, _settings.Port));
        var app = builder.Build();

        app.MapGet("/", async ctx =>
        {
            if (!await AuthorizeAsync(ctx, ctx.Request.Query["t"])) return;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers["Cache-Control"] = "no-store";
            await ctx.Response.WriteAsync(LoadPage(_settings.PollMs));
        });
        app.MapGet("/api/state", async ctx =>
        {
            if (!await AuthorizeAsync(ctx, ctx.Request.Headers["X-Token"])) return;
            var snapshot = await _host.GetSnapshotAsync(Math.Max(1, _settings.MaxMessages));
            var filtered = snapshot with
            {
                Rooms = _settings.AllowRoomSwitch ? snapshot.Rooms : null,
                AllowRoomSwitch = _settings.AllowRoomSwitch,
                AllowFileUpload = _settings.AllowFileUpload,
            };
            ctx.Response.Headers["Cache-Control"] = "no-store";
            await ctx.Response.WriteAsJsonAsync(filtered, JsonOptions);
        });
        app.MapPost("/api/send", async ctx =>
        {
            if (!await AuthorizeAsync(ctx, ctx.Request.Headers["X-Token"])) return;
            SendRequest? body;
            try { body = await ctx.Request.ReadFromJsonAsync<SendRequest>(JsonOptions); }
            catch (JsonException) { body = null; }
            var text = body?.Text?.Trim() ?? "";
            if (text.Length == 0 || text.Length > _settings.MaxTextChars)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("発言が空か、長すぎます");
                return;
            }
            var accepted = await _host.SendAsync(text);
            if (!accepted) ctx.Response.StatusCode = StatusCodes.Status409Conflict;
            await ctx.Response.WriteAsJsonAsync(new { ok = accepted }, JsonOptions);
        });
        app.MapPost("/api/room", async ctx =>
        {
            if (!await AuthorizeAsync(ctx, ctx.Request.Headers["X-Token"])) return;
            if (!_settings.AllowRoomSwitch)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("会議室切り替えは無効です");
                return;
            }
            RoomSwitchRequest? body;
            try { body = await ctx.Request.ReadFromJsonAsync<RoomSwitchRequest>(JsonOptions); }
            catch (JsonException) { body = null; }
            if (body is null || body.Index < 0)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("会議室の指定が不正です");
                return;
            }
            var switched = await _host.SwitchRoomAsync(body.Index);
            if (!switched) ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsJsonAsync(new { ok = switched }, JsonOptions);
        });
        app.MapPost("/api/upload", async ctx =>
        {
            if (!await AuthorizeAsync(ctx, ctx.Request.Headers["X-Token"])) return;
            if (!_settings.AllowFileUpload)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("ファイル送信は無効です");
                return;
            }
            if (!ctx.Request.HasFormContentType)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("multipart/form-data で送信してください");
                return;
            }

            var maxFiles = Math.Max(1, _settings.MaxUploadFiles);
            var maxBytes = Math.Max(1L, _settings.MaxUploadBytes);
            var maxRequestBytes = maxBytes * maxFiles + 1024L * 1024L;
            var bodySizeFeature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodySizeFeature is { IsReadOnly: false })
            {
                bodySizeFeature.MaxRequestBodySize = maxRequestBytes;
            }
            if (ctx.Request.ContentLength is long contentLength && contentLength > maxRequestBytes)
            {
                ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await ctx.Response.WriteAsync("送信データ全体が上限を超えています");
                return;
            }

            IFormCollection form;
            try
            {
                form = await ctx.Request.ReadFormAsync();
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await ctx.Response.WriteAsync("送信データ全体が上限を超えています");
                return;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or BadHttpRequestException)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("アップロードデータの読み取りに失敗しました");
                return;
            }

            var text = form["text"].ToString().Trim();
            if (text.Length > _settings.MaxTextChars)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("発言が長すぎます");
                return;
            }
            if (form.Files.Count > maxFiles)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync($"ファイル数は最大 {maxFiles} 件までです");
                return;
            }
            if (text.Length == 0 && form.Files.Count == 0)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("発言またはファイルが必要です");
                return;
            }

            var savedPaths = new List<string>();
            string? uploadDir = null;
            var accepted = false;
            try
            {
                if (form.Files.Count > 0)
                {
                    uploadDir = Path.Combine(Path.GetTempPath(), "NamakeKaigiRemoteUpload", Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(uploadDir);
                    foreach (var file in form.Files)
                    {
                        if (file.Length <= 0 || file.Length > maxBytes)
                        {
                            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await ctx.Response.WriteAsync("ファイルサイズが上限を超えているか空です");
                            return;
                        }
                        var safeName = SanitizeFileName(file.FileName);
                        var destPath = GetUniqueFilePath(uploadDir, safeName);
                        await using var fs = File.Create(destPath);
                        await file.CopyToAsync(fs);
                        savedPaths.Add(destPath);
                    }
                }

                accepted = await _host.SendWithFilesAsync(text, savedPaths);
                if (!accepted) ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                await ctx.Response.WriteAsJsonAsync(new { ok = accepted, files = savedPaths.Count }, JsonOptions);
            }
            finally
            {
                if (!accepted && uploadDir is not null)
                {
                    TryDeleteDirectory(uploadDir);
                }
            }
        });

        CleanupStaleUploadDirs();
        await app.StartAsync();
        _app = app;
        Port = new Uri(app.Urls.First()).Port;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>合言葉を確かめる。違えば、少し待ってから401を返す(総当たりを遅くする)。</summary>
    private async Task<bool> AuthorizeAsync(HttpContext ctx, string? given)
    {
        if (RemoteAccess.TokenMatches(_token, given)) return true;
        await Task.Delay(Math.Max(0, _settings.FailDelayMs));
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await ctx.Response.WriteAsync("合言葉が違います");
        return false;
    }

    /// <summary>ページのHTMLを読み込み、設定値(更新の間隔)を埋め込む。</summary>
    private static string LoadPage(int pollMs)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("remote.html")
                           ?? throw new InvalidOperationException("remote.html が組み込まれていません");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("__POLL_MS__", Math.Max(500, pollMs).ToString());
    }

    /// <summary>送信リクエストの本体。</summary>
    private sealed record SendRequest(string? Text);

    /// <summary>会議室切り替えリクエストの本体。</summary>
    private sealed record RoomSwitchRequest(int Index);

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>アップロードされたファイル名から危険な文字・相対記号・予約名を取り除き安全なファイル名にする。</summary>
    private static string SanitizeFileName(string? rawName)
    {
        var normalized = (rawName ?? "").Replace('\\', '/');
        var name = Path.GetFileName(normalized);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
        {
            return $"upload_{Guid.NewGuid():N}.bin";
        }
        var stem = Path.GetFileNameWithoutExtension(name);
        if (ReservedWindowsNames.Contains(stem))
        {
            name = "_" + name;
        }
        return name;
    }

    /// <summary>同一フォルダ内で同名ファイルが衝突しない一意な保存先パスを返す。</summary>
    private static string GetUniqueFilePath(string dir, string fileName)
    {
        var candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate)) return candidate;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 1; ; i++)
        {
            var next = Path.Combine(dir, $"{stem}_{i}{ext}");
            if (!File.Exists(next)) return next;
        }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 一時フォルダ削除失敗は処理継続を妨げない
        }
    }

    private static void CleanupStaleUploadDirs()
    {
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "NamakeKaigiRemoteUpload");
            if (!Directory.Exists(root)) return;
            var cutoff = DateTime.UtcNow.AddHours(-24);
            foreach (var dir in Directory.GetDirectories(root))
            {
                if (Directory.GetLastWriteTimeUtc(dir) < cutoff) TryDeleteDirectory(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 一時掃除失敗は無視
        }
    }

    /// <summary>サーバーを止める。</summary>
    public async ValueTask DisposeAsync()
    {
        if (_app is null) return;
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }
}
