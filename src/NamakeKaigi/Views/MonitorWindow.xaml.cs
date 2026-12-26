using System.Windows;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Views;

/// <summary>
/// ナマケモニターウィンドウのコードビハインド。WebView2 コントロールの初期化橋渡しのみを担当します。
/// </summary>
public partial class MonitorWindow : Window
{
    private readonly MonitorViewModel _viewModel;

    /// <summary>
    /// <see cref="MonitorWindow"/> を初期化します。
    /// </summary>
    /// <param name="viewModel">バインドするモニター ViewModel。</param>
    public MonitorWindow(MonitorViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _viewModel;
        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnWindowLoaded;
        await _viewModel.InitializeBrowserAsync(BrowserWebView);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Closed -= OnWindowClosed;
        _viewModel.Dispose();
    }
}
