using System.Windows;
using NamakeKaigi.Models;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Views;

/// <summary>ループ設定画面から直接「工程」を新規作成・編集するダイアログ。</summary>
public partial class StepEditWindow : Window
{
    private readonly StepEditViewModel _viewModel;

    /// <summary>編集結果(保存された場合のみ非null)。</summary>
    public ScheduledJob? Result { get; private set; }

    /// <summary>工程編集ダイアログを作る。</summary>
    /// <param name="viewModel">編集状態の ViewModel</param>
    public StepEditWindow(StepEditViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanSave) return;
        Result = _viewModel.Build();
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
