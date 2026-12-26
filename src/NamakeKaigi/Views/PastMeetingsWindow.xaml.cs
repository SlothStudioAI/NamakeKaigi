using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NamakeKaigi.Models;

namespace NamakeKaigi.Views;

/// <summary>過去の会議の一覧から1つ選んで開き直すダイアログ。</summary>
public partial class PastMeetingsWindow : Window
{
    /// <summary>初期状態で一覧に表示する最大件数。</summary>
    public const int DefaultDisplayLimit = 20;

    private List<SavedMeetingSummary> _allMeetings;
    private readonly Action<SavedMeetingSummary> _onSelected;
    private readonly Dictionary<string, string> _searchTextCache = new();
    private bool _showAll;

    /// <summary>過去の会議一覧ダイアログを作る。</summary>
    /// <param name="meetings">過去の会議一覧(新しい順)</param>
    /// <param name="onSelected">「そのまま開く」が選ばれたときに呼ぶ処理</param>
    public PastMeetingsWindow(
        IReadOnlyList<SavedMeetingSummary> meetings,
        Action<SavedMeetingSummary> onSelected)
    {
        _allMeetings = meetings.ToList();
        _onSelected = onSelected;
        InitializeComponent();
        ApplyFilter();
    }

    /// <summary>一覧に表示する会議リストと非表示件数を計算する(スター付きを先頭にし、通常は1世代目・最大20件、検索・★のみ表示時は全対象から絞り込む)。</summary>
    public static (IReadOnlyList<SavedMeetingSummary> Visible, int HiddenCount) FilterForDisplay(
        IReadOnlyList<SavedMeetingSummary> all,
        bool hideScheduled,
        bool showAll,
        int limit = DefaultDisplayLimit,
        string? query = null,
        Func<SavedMeetingSummary, string>? textProvider = null,
        bool starredOnly = false)
    {
        var baseList = hideScheduled ? all.Where(m => !m.IsScheduled).ToList() : all.ToList();
        if (starredOnly)
            baseList = baseList.Where(m => m.IsStarred).ToList();

        var terms = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length > 0)
        {
            var getText = textProvider ?? Services.MeetingStore.ReadSearchableText;
            var matched = baseList
                .Where(m =>
                {
                    var text = getText(m);
                    return terms.All(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
                })
                .OrderByDescending(m => m.IsStarred)
                .ToList();
            return (matched, 0);
        }

        if (starredOnly)
            return (baseList, 0);

        if (showAll)
            return (baseList.OrderByDescending(m => m.IsStarred).ToList(), 0);

        var latestGen = baseList
            .Where(m => m.IsStarred || !m.IsHandedOver)
            .OrderByDescending(m => m.IsStarred)
            .Take(Math.Max(1, limit))
            .ToList();
        return (latestGen, Math.Max(0, baseList.Count - latestGen.Count));
    }

    private string GetCachedSearchableText(SavedMeetingSummary item)
    {
        if (!_searchTextCache.TryGetValue(item.FolderPath, out var text))
        {
            text = Services.MeetingStore.ReadSearchableText(item);
            _searchTextCache[item.FolderPath] = text;
        }
        return text;
    }

    private void ApplyFilter()
    {
        if (_allMeetings is null || MeetingsList is null) return;
        var hideScheduled = HideScheduledCheckBox.IsChecked == true;
        var starredOnly = StarredOnlyCheckBox?.IsChecked == true;
        var query = SearchBox?.Text ?? "";
        var hasQuery = !string.IsNullOrWhiteSpace(query);
        if (SearchPlaceholder is not null)
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;
        if (ClearSearchButton is not null)
            ClearSearchButton.Visibility = string.IsNullOrEmpty(query) ? Visibility.Collapsed : Visibility.Visible;

        var prevSelectedPath = (MeetingsList.SelectedItem as SavedMeetingSummary)?.FolderPath;
        var (visible, hiddenCount) = FilterForDisplay(_allMeetings, hideScheduled, _showAll, DefaultDisplayLimit, query, GetCachedSearchableText, starredOnly);
        MeetingsList.ItemsSource = visible;

        if (ShowMoreButton is not null)
        {
            ShowMoreButton.Visibility = !hasQuery && !starredOnly && hiddenCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowMoreButton.Content = $"もっと見る（他 {hiddenCount}件）";
        }

        if (visible.Count == 0)
        {
            EmptyHint.Text = hasQuery
                ? "一致する過去の会議が見つかりませんでした。"
                : starredOnly
                    ? "スター付きの会議がまだありません。"
                    : "保存されている過去の会議がまだありません。";
            EmptyHint.Visibility = Visibility.Visible;
            UpdateButtons();
        }
        else
        {
            EmptyHint.Visibility = Visibility.Collapsed;
            var keepIdx = prevSelectedPath is null
                ? -1
                : visible.ToList().FindIndex(m => string.Equals(m.FolderPath, prevSelectedPath, StringComparison.OrdinalIgnoreCase));
            MeetingsList.SelectedIndex = keepIdx >= 0 ? keepIdx : 0;
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnClearSearch(object sender, RoutedEventArgs e)
    {
        if (SearchBox is null) return;
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    private void OnShowMore(object sender, RoutedEventArgs e)
    {
        _showAll = true;
        ApplyFilter();
    }

    private void UpdateButtons()
    {
        var selected = MeetingsList.SelectedItem as SavedMeetingSummary;
        OpenButton.IsEnabled = selected is not null;
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e) => ApplyFilter();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e) => ChooseSelected();

    private void OnOpen(object sender, RoutedEventArgs e) => ChooseSelected();

    private void ChooseSelected()
    {
        if (MeetingsList.SelectedItem is not SavedMeetingSummary item) return;
        _onSelected(item);
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnItemContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SavedMeetingSummary item, ContextMenu: { } menu }) return;
        if (menu.Items.Count < 2) return;
        if (menu.Items[0] is MenuItem hideItem)
            hideItem.Visibility = item.IsHandedOver ? Visibility.Collapsed : Visibility.Visible;
        if (menu.Items[1] is MenuItem unhideItem)
            unhideItem.Visibility = item.IsHandedOver ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnHideMeeting(object sender, RoutedEventArgs e) => SetSelectedHandedOver(sender, true);

    private void OnUnhideMeeting(object sender, RoutedEventArgs e) => SetSelectedHandedOver(sender, false);

    private void OnStarButtonDoubleClick(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void OnToggleStar(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: SavedMeetingSummary item }) return;
        var next = !item.IsStarred;
        try
        {
            Services.MeetingStore.SetStarred(item.FolderPath, next);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"スターの保存に失敗しました。\n{ex.Message}", "ナマケ会議", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var idx = _allMeetings.FindIndex(m => string.Equals(m.FolderPath, item.FolderPath, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _allMeetings[idx] = _allMeetings[idx] with { IsStarred = next };
        ApplyFilter();
    }

    private void SetSelectedHandedOver(object sender, bool handedOver)
    {
        if (sender is not MenuItem { DataContext: SavedMeetingSummary item }) return;
        Services.MeetingStore.SetHandedOver(item.FolderPath, handedOver);
        var idx = _allMeetings.FindIndex(m => string.Equals(m.FolderPath, item.FolderPath, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _allMeetings[idx] = _allMeetings[idx] with { IsHandedOver = handedOver };
        ApplyFilter();
    }
}
