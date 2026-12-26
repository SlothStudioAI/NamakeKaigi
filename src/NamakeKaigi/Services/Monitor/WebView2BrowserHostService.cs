using System.IO;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using NamakeKaigi.Models;

namespace NamakeKaigi.Services.Monitor;

/// <summary>
/// WebView2 コントロールを用いてブラウザ操作・DOM 検査・JS 実行を提供するサービス。
/// </summary>
public sealed class WebView2BrowserHostService : IBrowserHostService, IDisposable
{
    private WebView2? _webView;
    private bool _disposed;

    /// <inheritdoc />
    public bool IsInitialized { get; private set; }

    /// <inheritdoc />
    public string? CurrentUrl => _webView?.CoreWebView2?.Source;

    /// <inheritdoc />
    public event EventHandler<bool>? NavigationCompleted;

    /// <inheritdoc />
    public async Task InitializeAsync(object webViewControl, string userDataFolder)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (webViewControl is not WebView2 webView)
        {
            throw new ArgumentException("WebView2 コントロールを指定してください。", nameof(webViewControl));
        }

        DetachCurrentWebView();

        _webView = webView;
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder);
            if (_disposed)
            {
                DetachCurrentWebView(disposeWebView: true);
                return;
            }

            await webView.EnsureCoreWebView2Async(environment);
            if (_disposed)
            {
                DetachCurrentWebView(disposeWebView: true);
                return;
            }

            webView.CoreWebView2.NavigationCompleted += OnCoreNavigationCompleted;
            IsInitialized = true;
        }
        catch
        {
            DetachCurrentWebView(disposeWebView: _disposed);
            throw;
        }
    }

    /// <inheritdoc />
    public Task NavigateAsync(Uri uri)
    {
        EnsureInitialized();
        _webView!.CoreWebView2.Navigate(uri.AbsoluteUri);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task NavigateToHtmlAsync(string html)
    {
        EnsureInitialized();
        _webView!.CoreWebView2.NavigateToString(html);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<PageShareSnapshot> InspectPageAsync(
        int maxVisibleTextLength,
        string? overrideUrl = null,
        string? overrideTitle = null,
        bool includeDomHints = false)
    {
        EnsureInitialized();
        var script = PageShareEvaluator.BuildInspectionScript(includeDomHints);
        var rawJson = await _webView!.CoreWebView2.ExecuteScriptAsync(script);
        return PageShareEvaluator.EvaluateFromScriptResult(
            rawJson,
            maxVisibleTextLength,
            overrideUrl,
            overrideTitle);
    }

    /// <inheritdoc />
    public async Task<byte[]> CapturePreviewPngAsync()
    {
        EnsureInitialized();
        using var stream = new MemoryStream();
        await _webView!.CoreWebView2.CapturePreviewAsync(
            CoreWebView2CapturePreviewImageFormat.Png,
            stream);
        return stream.ToArray();
    }

    /// <inheritdoc />
    public async Task<ScriptExecutionResult> ExecuteScriptAsync(string script)
    {
        EnsureInitialized();
        var result = await _webView!.CoreWebView2.ExecuteScriptWithResultAsync(script);
        // WebView2 は Succeeded の真偽に応じて反対側 (Exception / ResultAsJson) の参照で
        // COM 例外 (E_INVALIDARG) を投げるため、成功時・失敗時で参照するプロパティを分ける。
        if (result.Succeeded)
        {
            return PageShareEvaluator.FormatScriptResult(true, result.ResultAsJson, null);
        }

        return PageShareEvaluator.FormatScriptResult(false, null, result.Exception?.Message);
    }

    private void OnCoreNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        NavigationCompleted?.Invoke(this, e.IsSuccess);
    }

    private void EnsureInitialized()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!IsInitialized || _webView?.CoreWebView2 is null)
        {
            throw new InvalidOperationException("WebView2 の初期化が完了していません。");
        }
    }

    private void DetachCurrentWebView(bool disposeWebView = false)
    {
        if (_webView?.CoreWebView2 is not null)
        {
            _webView.CoreWebView2.NavigationCompleted -= OnCoreNavigationCompleted;
        }

        if (disposeWebView && _webView is not null)
        {
            _webView.Dispose();
        }

        _webView = null;
        IsInitialized = false;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DetachCurrentWebView(disposeWebView: true);
    }
}
