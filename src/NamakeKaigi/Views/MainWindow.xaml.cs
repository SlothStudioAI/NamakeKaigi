using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Views;

/// <summary>メイン画面。見た目のための処理(発言が増えたら一番下へスクロール、フォルダ・ハーネス設定ダイアログの表示)だけを持つ。</summary>
public partial class MainWindow : Window
{
    private const double BottomTolerance = 24;

    private RosterWindow? _rosterWindow;
    private MonitorWindow? _monitorWindow;
    private MonitorViewModel? _monitorViewModel;
    private ScheduleWindow? _scheduleWindow;
    private ScheduleCycleWindow? _scheduleCycleWindow;
    private ScheduleViewModel? _schedule;
    private ScheduleTimelineViewModel? _timeline;
    private DispatcherTimer? _timelineTimer;
    private double? _timelineDownX;
    private bool _timelineDragged;
    private System.Windows.Shapes.Line? _timelineScrubLine;
    private int _autoRunDeskIndex;
    private string? _autoRunDeskJobId;
    private List<TimelineDot> _autoRunEntries = new();
    private RemoteQrWindow? _remoteQrWindow;
    private string? _remoteUrl;

    /// <summary>メンバー名簿に出すメンバーを拾い上げる処理(起動時に設定される。なければ名簿は開けない)。</summary>
    public Func<IReadOnlyList<RosterMember>>? RosterScan { get; set; }

    /// <summary>「場所」の設定を読む処理(起動時に設定される。なければ「場所…」は何もしない)。</summary>
    public Func<PathSettings>? LoadLocations { get; set; }

    /// <summary>「場所」の設定を保存する処理(起動時に設定される)。</summary>
    public Action<PathSettings>? SaveLocations { get; set; }

    private MonitorSettings? _monitorSettings;

    /// <summary>モニター機能が有効かどうかの依存関係プロパティ(吹き出しの「📺」表示切替に使う)。</summary>
    public static readonly DependencyProperty IsMonitorEnabledProperty =
        DependencyProperty.Register(nameof(IsMonitorEnabled), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));

    /// <summary>モニター機能が有効ならtrue(既定はfalse)。</summary>
    public bool IsMonitorEnabled
    {
        get => (bool)GetValue(IsMonitorEnabledProperty);
        private set => SetValue(IsMonitorEnabledProperty, value);
    }

    /// <summary>ナマケモニターの設定(起動時に設定される)。</summary>
    public MonitorSettings? MonitorSettings
    {
        get => _monitorSettings;
        set
        {
            _monitorSettings = value;
            var enabled = value?.Enabled == true;
            IsMonitorEnabled = enabled;
            MonitorButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>画面を作る。</summary>
    public MainWindow()
    {
        InitializeComponent();
        // 発言のリストの ScrollViewer は、ItemsControl のテンプレートの中にあるので、テンプレートを作ってから取り出す
        _scrollers = new[] { ChatList, ClaudeList, GeminiList, ChappyList }.Select(ScrollerOf).ToArray();
        CommandManager.AddPreviewExecutedHandler(Input, OnInputPreviewExecuted);
        Input.PreviewKeyDown += OnInputPreviewKeyDown;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        foreach (var scroller in Scrollers)
        {
            _pinnedToBottom[scroller] = true;
            scroller.ScrollChanged += StickToBottom;
            scroller.PreviewMouseWheel += OnScrollerPreviewMouseWheel;
            scroller.PreviewKeyDown += OnScrollerPreviewKeyDown;
            // 切り替えて見える状態になったときも、一番下から始める
            scroller.IsVisibleChanged += (s, _) =>
            {
                if (s is ScrollViewer sv && sv.IsVisible) PinToBottom(sv);
            };
        }
        DataContextChanged += (_, e) =>
        {
            // 部屋(タブ)を切り替えると、映す部屋が変わる。前の部屋の見張りを外してから、新しい部屋を見張る
            if (e.OldValue is MainViewModel old)
            {
                old.Messages.CollectionChanged -= OnMessagesChanged;
                old.PropertyChanged -= OnRoomPropertyChanged;
                old.ScrollToMessageRequested -= OnScrollToMessageRequested;
                old.AssistantMessageCompleted -= OnAssistantMessageCompleted;
            }
            if (e.NewValue is not MainViewModel vm) return;
            vm.Messages.CollectionChanged += OnMessagesChanged;
            vm.PropertyChanged += OnRoomPropertyChanged;
            vm.ScrollToMessageRequested += OnScrollToMessageRequested;
            vm.AssistantMessageCompleted += OnAssistantMessageCompleted;
            UpdateSplitColumns(vm);
            // 切り替えた部屋も、一番下から見せる
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                foreach (var scroller in Scrollers) PinToBottom(scroller);
            }));
        };
    }

    /// <summary>映している部屋の参加者が変わったら、「別々に見る」の列を作り直す。</summary>
    private void OnRoomPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (sender is MainViewModel vm
            && args.PropertyName is nameof(MainViewModel.ClaudePresent) or nameof(MainViewModel.GeminiPresent)
                or nameof(MainViewModel.ChappyPresent))
        {
            UpdateSplitColumns(vm);
        }
    }

    // 別々に見る画面の、列の最小の幅(参加している列だけに効かせる)
    private const double SplitColumnMinWidth = 240;

    // 列の間の隙間(仕切りの幅を含む)
    private const double SplitGapWidth = 12;

    /// <summary>
    /// 「別々に見る」画面の列を、参加している人だけにする。いない人の列は幅0にし、隣り合う列の間にだけ隙間(と仕切り)を置く。
    /// 列は 0=クローディ・2=ジェミリー・4=チャッピー、隙間は 1・3。クローディとチャッピーだけのときは、隙間は置くが仕切りは出さない(ドラッグで動かせるのは、隣り合う列の間だけ)。
    /// </summary>
    /// <param name="vm">画面の状態(誰が参加しているか)</param>
    private void UpdateSplitColumns(MainViewModel vm)
    {
        bool[] present = { vm.ClaudePresent, vm.GeminiPresent, vm.ChappyPresent };
        var columns = SplitGrid.ColumnDefinitions;
        for (var i = 0; i < present.Length; i++)
        {
            columns[i * 2].Width = present[i] ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            columns[i * 2].MinWidth = present[i] ? SplitColumnMinWidth : 0;
        }
        var gapAfterClaude = present[0] && (present[1] || present[2]);
        var gapAfterGemini = present[1] && present[2];
        columns[1].Width = new GridLength(gapAfterClaude ? SplitGapWidth : 0);
        columns[3].Width = new GridLength(gapAfterGemini ? SplitGapWidth : 0);
        ColumnSplitter.Visibility = present[0] && present[1] ? Visibility.Visible : Visibility.Collapsed;
        ColumnSplitter2.Visibility = gapAfterGemini ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>作業フォルダの札が押されたとき。フォルダ選択の窓を開き、選ばれたフォルダを作業フォルダにする。</summary>
    private void OnChooseWorkDir(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "作業フォルダを選ぶ" };
        // 設定のパスは「/」区切りなので、Windows用の「\」区切りにそろえる(そのままだと、窓が開けずに落ちる)
        var start = vm.WorkDir.Length > 0 ? System.IO.Path.GetFullPath(vm.WorkDir) : "";
        if (System.IO.Directory.Exists(start)) dialog.InitialDirectory = start;
        if (dialog.ShowDialog(this) == true) vm.ChangeWorkDir(dialog.FolderName);
    }

    /// <summary>カードの歯車(ツール・許可の設定)が押されたとき。AIに応じたハーネス設定画面を開く。</summary>
    private void OnOpenHarness(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is not FrameworkElement { DataContext: MemberViewModel member }) return;

        if (member.Participant.Id == Participants.ClaudeId)
        {
            var current = vm.GetClaudeSettings();
            if (current is null) return;
            var dlg = new HarnessWindow(current, vm.UpdateClaudeHarness, vm.LoadClaudeConnectorsAsync) { Owner = this };
            dlg.ShowDialog();
        }
        else if (member.Participant.Id is Participants.GeminiId or Participants.AgyClaudeId or Participants.AgyChappyId)
        {
            var current = vm.GetAgySettings();
            if (current is null) return;
            var dlg = new HarnessWindow(current, vm.CheckAgyUpdateAsync) { Owner = this };
            dlg.ShowDialog();
        }
        else if (member.Participant.Id == Participants.ChappyId)
        {
            var dlg = new HarnessWindow(new CodexSettings()) { Owner = this };
            dlg.ShowDialog();
        }
    }

    /// <summary>「＋ メンバー追加」ボタンが押されたとき、追加候補のポップアップを開閉する。</summary>
    private void OnToggleAddMemberPopup(object sender, RoutedEventArgs e)
    {
        AddMemberPopup.IsOpen = !AddMemberPopup.IsOpen;
    }

    /// <summary>「＋ メンバー追加」の候補から1人が選ばれたとき、その会議に追加する。</summary>
    private void OnAddMemberClick(object sender, RoutedEventArgs e)
    {
        AddMemberPopup.IsOpen = false;
        if (DataContext is not MainViewModel vm) return;
        if (sender is not FrameworkElement { DataContext: MemberViewModel member }) return;
        vm.AddMemberToRoom(member.Participant.Id);
    }

    /// <summary>入力欄へファイル・フォルダがドラッグされてきたとき。TextBoxの既定動作より優先してコピー受け入れにする。</summary>
    private void OnInputDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    /// <summary>入力欄へファイル・フォルダがドロップされたとき。添付一覧へ追加する。</summary>
    private void OnInputDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            vm.AddAttachments(files);
            e.Handled = true;
        }
    }

    /// <summary>「📎」ボタンが押されたとき。ファイル選択ダイアログを開いて添付する。</summary>
    private void OnAttachFile(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "添付するファイルを選ぶ(フォルダはドラッグ&ドロップで添付できます)",
            Multiselect = true,
        };
        var start = vm.WorkDir.Length > 0 ? System.IO.Path.GetFullPath(vm.WorkDir) : "";
        if (System.IO.Directory.Exists(start)) dlg.InitialDirectory = start;
        if (dlg.ShowDialog(this) == true)
        {
            vm.AddAttachments(dlg.FileNames);
        }
    }

    /// <summary>添付チップの「✕」が押されたとき。その添付を外す。</summary>
    private void OnRemoveAttachment(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (sender is FrameworkElement { DataContext: AttachmentItem item })
        {
            vm.RemoveAttachment(item);
        }
    }

    /// <summary>「🎤」ボタンが押されたとき。入力欄にフォーカスしてWindows標準の音声入力(Win+H)を起動する。</summary>
    private void OnVoiceInput(object sender, RoutedEventArgs e)
    {
        Input.Focus();
        Input.CaretIndex = Input.Text.Length;
        VoiceInputHelper.LaunchWindowsVoiceTyping();
    }

    /// <summary>「過去の会議」が押されたとき。一覧ダイアログを開いて、選ばれた会議を復元する。</summary>
    private void OnOpenPastMeetings(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var meetings = vm.ListPastMeetings();
        var dlg = new PastMeetingsWindow(
            meetings,
            selected =>
            {
                if (vm.Rooms is { } rooms)
                {
                    var (target, alreadyOpen, blocked, addedNewTab) = rooms.PrepareRoomForPastMeeting(selected.FolderPath, checkAlreadyOpen: true);
                    if (blocked)
                    {
                        MessageBox.Show(this,
                            "会議室タブが上限に達しているため開けません。\n不要なタブを閉じてからもう一度お試しください。",
                            "ナマケ会議", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    if (alreadyOpen || target is null) return;
                    if (!target.OpenPastMeeting(selected.FolderPath) && addedNewTab)
                        rooms.Close(target);
                }
                else
                {
                    vm.OpenPastMeeting(selected.FolderPath);
                }
            })
        {
            Owner = this,
        };
        dlg.ShowDialog();
    }

    private Point _tabDragStart;
    private MainViewModel? _draggedRoom;

    /// <summary>タブを押し始めた位置と部屋を覚える(名前変更中や✕ボタン上ではドラッグを始めない)。</summary>
    private void OnRoomTabPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _draggedRoom = null;
        if (sender is not FrameworkElement { DataContext: MainViewModel room } || room.IsRenamingRoom) return;
        if (e.OriginalSource is DependencyObject d && FindAncestorButtonCommand(d) == room.CloseRoomCommand) return;
        _tabDragStart = e.GetPosition(this);
        _draggedRoom = room;
    }

    /// <summary>一定距離以上ドラッグされたら、タブの並び替えドラッグを開始する。</summary>
    private void OnRoomTabPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedRoom is null) return;
        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _tabDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - _tabDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }
        var room = _draggedRoom;
        _draggedRoom = null;
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(typeof(MainViewModel), room), DragDropEffects.Move);
    }

    /// <summary>タブのドラッグ受け入れ判定。</summary>
    private void OnRoomTabDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(MainViewModel)))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
    }

    /// <summary>別のタブ上にドロップされたら、タブの並び順を入れ替える。</summary>
    private void OnRoomTabDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MainViewModel target }) return;
        if (!e.Data.GetDataPresent(typeof(MainViewModel))) return;
        if (e.Data.GetData(typeof(MainViewModel)) is not MainViewModel source) return;
        (DataContext as MainViewModel)?.Rooms?.Move(source, target);
        e.Handled = true;
    }

    /// <summary>クリック元から親へたどって、ボタンの Command を取得する(✕ボタン判定用)。</summary>
    private static ICommand? FindAncestorButtonCommand(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is System.Windows.Controls.Button btn) return btn.Command;
            current = current is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    /// <summary>会議室のタブがダブルクリックされたとき。その場で、名前を書き換えられるようにする。</summary>
    private void OnRoomTabDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MainViewModel room }) return;
        room.BeginRenameRoom();
        e.Handled = true;
    }

    /// <summary>名前の入力欄でキーが押されたとき。Enterで決め、Escでやめる。</summary>
    private void OnRoomTitleEditKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MainViewModel room }) return;
        if (e.Key == Key.Enter)
        {
            room.CommitRenameRoom();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            room.CancelRenameRoom();
            e.Handled = true;
        }
    }

    /// <summary>名前の入力欄から、ほかへ移ったとき。入力した名前を決める(EnterやEscで終わったあとは、何もしない)。</summary>
    private void OnRoomTitleEditLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MainViewModel room }) room.CommitRenameRoom();
    }

    /// <summary>名前の入力欄が見えるようになったとき。すぐ打てるよう、入力欄に移って、全体を選ぶ。</summary>
    private void OnRoomTitleEditVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || sender is not TextBox box) return;
        box.Dispatcher.BeginInvoke(() =>
        {
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Input);
    }

    /// <summary>「メンバー名簿」が押されたとき。名簿の窓を開く(会話と並べて見られるよう、閉じなくても操作できる。開いていれば前に出す)。</summary>
    private void OnOpenRoster(object sender, RoutedEventArgs e)
    {
        if (RosterScan is null) return;
        if (_rosterWindow is not null)
        {
            _rosterWindow.Activate();
            return;
        }
        var appearance = (DataContext as MainViewModel)?.Appearance;
        _rosterWindow = new RosterWindow(new RosterViewModel(RosterScan, appearance)) { Owner = this };
        _rosterWindow.Closed += (_, _) => _rosterWindow = null;
        _rosterWindow.Show();
    }

    /// <summary>「モニター」が押されたとき。ナマケモニターの窓をオンデマンドで開く(開いていれば前に出す)。</summary>
    private void OnOpenMonitor(object sender, RoutedEventArgs e)
    {
        if (!IsMonitorEnabled) return;
        if (_monitorWindow is not null)
        {
            _monitorWindow.Activate();
            return;
        }

        var vm = new MonitorViewModel(
            new Services.Monitor.WebView2BrowserHostService(),
            new Services.Monitor.WpfFileDialogService(),
            new Services.Monitor.WpfClipboardService(),
            MonitorSettings ?? new MonitorSettings(),
            text => (DataContext as MainViewModel)?.AppendInputText(text),
            path => (DataContext as MainViewModel)?.AddAttachments(new[] { path }));
        _monitorViewModel = vm;
        _monitorWindow = new MonitorWindow(vm) { Owner = this };
        _monitorWindow.Closed += (_, _) =>
        {
            _monitorWindow = null;
            _monitorViewModel = null;
        };
        _monitorWindow.Show();
    }

    /// <summary>吹き出しの「📺」が押されたとき。必要ならモニターを開き、発言内容を直接モニターへ映す。</summary>
    internal async Task ProjectMessageToMonitorAsync(MessageViewModel msg)
    {
        if (!IsMonitorEnabled || string.IsNullOrWhiteSpace(msg.Text))
        {
            return;
        }

        if (_monitorWindow is null || _monitorViewModel is null)
        {
            OnOpenMonitor(this, new RoutedEventArgs());
        }

        if (_monitorViewModel is not null)
        {
            var title = string.IsNullOrWhiteSpace(msg.DisplayName) ? "発言プレビュー" : $"{msg.DisplayName} の発言";
            await _monitorViewModel.ProjectMarkdownTextAsync(title, msg.Text);
        }
    }

    /// <summary>会議で AI の返答が確定したとき、モニターが開いていれば WorkDir 配下のローカル .md のみ自動投影する。</summary>
    private async void OnAssistantMessageCompleted(MainViewModel sender, string messageText)
    {
        if (_monitorWindow is null || _monitorViewModel is null)
        {
            return;
        }

        var candidates = Services.Monitor.InputTargetResolver.ExtractLocalMarkdownCandidates(messageText);
        foreach (var candidate in candidates)
        {
            await _monitorViewModel.ProjectMarkdownFromMeetingAsync(candidate, sender.WorkDir);
        }
    }

    /// <summary>リモートのURL(合言葉つき)。nullならリモートは動いていない(「スマホ」ボタンも出さない)。</summary>
    public string? RemoteUrl
    {
        get => _remoteUrl;
        set
        {
            _remoteUrl = value;
            RemoteButton.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// <summary>リモートのQRコードの窓を開く(開いていれば前に出す)。</summary>
    /// <param name="note">上に出す説明(なければ既定の説明)</param>
    public void ShowRemoteQr(string? note = null)
    {
        if (RemoteUrl is null) return;
        if (_remoteQrWindow is not null)
        {
            _remoteQrWindow.Activate();
            return;
        }
        _remoteQrWindow = new RemoteQrWindow(RemoteUrl, note) { Owner = this };
        _remoteQrWindow.Closed += (_, _) => _remoteQrWindow = null;
        _remoteQrWindow.Show();
    }

    /// <summary>「スマホ」が押されたとき。QRコードの窓を開く。</summary>
    private void OnOpenRemoteQr(object sender, RoutedEventArgs e) => ShowRemoteQr();

    /// <summary>予約(定期実行)の状態。nullなら自動実行の機能は使わない(ボタンも出さない)。</summary>
    public ScheduleViewModel? Schedule
    {
        get => _schedule;
        set
        {
            if (_schedule is not null) _schedule.TimelineChanged -= OnScheduleTimelineChanged;
            _schedule = value;
            var vis = value is null ? Visibility.Collapsed : Visibility.Visible;
            ScheduleButton.Visibility = vis; // 予約の機能を使うときだけ、ボタンを出す
            AutoRunHeaderGrid.Visibility = vis;
            if (value is not null)
            {
                _timeline = new ScheduleTimelineViewModel(value, () => DateTime.Now);
                value.TimelineChanged += OnScheduleTimelineChanged;
                EnsureTimelineTimer();
                RenderTimeline();
                RefreshAutoRunDesk();
            }
            else
            {
                _timeline = null;
                _timelineTimer?.Stop();
            }
        }
    }

    private void EnsureTimelineTimer()
    {
        if (_timelineTimer is not null)
        {
            _timelineTimer.Start();
            return;
        }
        _timelineTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _timelineTimer.Tick += (_, _) =>
        {
            _timeline?.Refresh();
            RenderTimeline();
            RefreshAutoRunDesk();
        };
        _timelineTimer.Start();
    }

    private void OnScheduleTimelineChanged() => Dispatcher.InvokeAsync(() =>
    {
        RenderTimeline();
        RefreshAutoRunDesk();
    });

    private void OnOpenScheduleCycle(object sender, RoutedEventArgs e) => OpenScheduleCycle();

    private void OnTimelineSizeChanged(object sender, SizeChangedEventArgs e) => RenderTimeline();

    private void OnTimelinePrevDay(object sender, RoutedEventArgs e)
    {
        if (_timeline is null) return;
        _timeline.MoveDay(-1);
        RenderTimeline();
    }

    private void OnTimelineNextDay(object sender, RoutedEventArgs e)
    {
        if (_timeline is null) return;
        _timeline.MoveDay(1);
        RenderTimeline();
    }

    private void OnTimelineMouseDown(object sender, MouseButtonEventArgs e)
    {
        _timelineDownX = e.GetPosition(TimelineCanvas).X;
        _timelineDragged = false;
        TimelineCanvas.CaptureMouse();
    }

    private void OnTimelineMouseMove(object sender, MouseEventArgs e)
    {
        if (_timeline is null) return;
        var (left, trackW) = TimelineTrackBounds(TimelineCanvas.ActualWidth);
        if (trackW <= 1) return;
        var x = e.GetPosition(TimelineCanvas).X;
        if (_timelineDownX.HasValue && Math.Abs(x - _timelineDownX.Value) > 8) _timelineDragged = true;
        var ratio = (x - left) / trackW;
        _timeline.ScrubTo(ratio);
        UpdateTimelineScrubVisual(left, trackW, ratio);
    }

    private void OnTimelineMouseUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (TimelineCanvas.IsMouseCaptured) TimelineCanvas.ReleaseMouseCapture();
        var clicked = _timelineDownX.HasValue && !_timelineDragged;
        _timelineDownX = null;
        _timelineDragged = false;
        if (!clicked) return;

        var (left, trackW) = TimelineTrackBounds(TimelineCanvas.ActualWidth);
        if (trackW > 1 && _timeline is not null)
        {
            var ratio = (e.GetPosition(TimelineCanvas).X - left) / trackW;
            var nearby = _timeline.FindNearbyDots(ratio, 0.03).ToList();
            if (nearby.Count == 1)
            {
                OpenDotDetail(nearby[0]);
                return;
            }
            if (nearby.Count > 1)
            {
                ShowNearbyDotsMenu(nearby);
                return;
            }
        }
        OpenScheduleCycle();
    }

    /// <summary>タイムライン上の近い時刻に複数の●が重なっているとき、選択メニューを表示する。</summary>
    private void ShowNearbyDotsMenu(IReadOnlyList<TimelineDot> dots)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = TimelineCanvas,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };
        foreach (var dot in dots.OrderBy(d => d.Time))
        {
            var item = new MenuItem { Header = $"{dot.Time:HH:mm}  {dot.JobName} ({dot.StatusLabel})" };
            var targetDot = dot;
            item.Click += (_, _) => OpenDotDetail(targetDot);
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) =>
        {
            _timeline?.ClearScrub();
            RenderTimeline();
        };
        // MouseLeftButtonUp の完了後に開かないと、左クリックの開放処理で即閉じることがある
        Dispatcher.InvokeAsync(() => menu.IsOpen = true, System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>タイムライン上の●や自動実行窓口から詳細ウィンドウを別画面で開く。</summary>
    private void OpenDotDetail(TimelineDot dot)
    {
        if (Schedule is null) return;
        var rooms = (DataContext as MainViewModel)?.Rooms;
        var win = new ScheduleDotDetailWindow(dot, Schedule, rooms, OpenScheduleCycle) { Owner = this };
        win.Show();
    }

    /// <summary>ループ設定画面の承認待ち詳細ボタンから、該当ジョブの詳細ウィンドウを開く。</summary>
    private void OpenApprovalDetailByJobId(string jobId)
    {
        if (Schedule is null) return;
        var approval = Schedule.WaitingApprovals.FirstOrDefault(a => a.JobId == jobId);
        if (approval is null) return;
        var item = Schedule.Items.FirstOrDefault(i => i.Job.Id == jobId);
        var dot = new TimelineDot(
            approval.JobId,
            item?.Name ?? approval.JobId,
            item?.GroupDisplayName ?? "",
            approval.CompletedAt,
            TimelineDotStatus.WaitingApproval,
            "承認待ち",
            approval.LogPath);
        OpenDotDetail(dot);
    }

    /// <summary>タイムライン右横の「自動実行・HITL窓口」を最新の状態（複数件対応）に更新する。</summary>
    private void RefreshAutoRunDesk()
    {
        if (Schedule is null) return;
        var itemsById = Schedule.Items.ToDictionary(i => i.Job.Id, i => i);
        var entries = new List<TimelineDot>();

        // 1. 承認待ち(HITL)を最優先で並べる(複数グループ対応)
        foreach (var approval in Schedule.WaitingApprovals)
        {
            var item = itemsById.TryGetValue(approval.JobId, out var found) ? found : null;
            entries.Add(new TimelineDot(
                approval.JobId,
                item?.Name ?? approval.JobId,
                item?.GroupDisplayName ?? "",
                approval.CompletedAt,
                TimelineDotStatus.WaitingApproval,
                "承認待ち",
                approval.LogPath));
        }

        // 2. いま実行中の予約を並べる
        foreach (var item in Schedule.Items.Where(i => i.IsRunning))
        {
            var started = Schedule.GetRunningStartedAt(item.Job.Id) ?? DateTime.Now;
            entries.Add(new TimelineDot(
                item.Job.Id,
                item.Name,
                item.GroupDisplayName,
                started,
                TimelineDotStatus.Running));
        }

        _autoRunEntries = entries;
        if (_autoRunEntries.Count == 0)
        {
            _autoRunDeskIndex = 0;
            _autoRunDeskJobId = null;
            var latest = _timeline?.Dots.LastOrDefault(d => d.Status is TimelineDotStatus.Completed or TimelineDotStatus.Error or TimelineDotStatus.Skipped);
            AutoRunDeskStatusText.Text = latest is not null
                ? $"前回: {latest.JobName} ({latest.StatusLabel})"
                : "自動実行: 待機中";
            AutoRunPrevButton.Visibility = Visibility.Collapsed;
            AutoRunNextButton.Visibility = Visibility.Collapsed;
            AutoRunDetailButton.Visibility = latest is not null ? Visibility.Visible : Visibility.Collapsed;
            AutoRunCommentBox.Visibility = Visibility.Collapsed;
            AutoRunApproveButton.Visibility = Visibility.Collapsed;
            AutoRunRetryButton.Visibility = Visibility.Collapsed;
            AutoRunStopButton.Visibility = Visibility.Collapsed;
            AutoRunCancelButton.Visibility = Visibility.Collapsed;
            return;
        }

        _autoRunDeskIndex = ResolveAutoRunDeskIndex(_autoRunEntries, _autoRunDeskJobId, _autoRunDeskIndex);
        var current = _autoRunEntries[_autoRunDeskIndex];
        _autoRunDeskJobId = current.JobId;
        var multi = _autoRunEntries.Count > 1;
        var prefix = current.Status == TimelineDotStatus.WaitingApproval ? "⏸ 承認待ち" : "▶ 実行中";
        var countLabel = multi ? $" ({_autoRunDeskIndex + 1}/{_autoRunEntries.Count})" : "";
        AutoRunDeskStatusText.Text = $"{prefix}{countLabel}: {current.JobName}";
        AutoRunDeskStatusText.ToolTip = current.ToolTipText;

        AutoRunPrevButton.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        AutoRunNextButton.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        AutoRunDetailButton.Visibility = Visibility.Visible;
        var isWaiting = current.Status == TimelineDotStatus.WaitingApproval;
        AutoRunCommentBox.Visibility = isWaiting ? Visibility.Visible : Visibility.Collapsed;
        AutoRunApproveButton.Visibility = isWaiting ? Visibility.Visible : Visibility.Collapsed;
        AutoRunRetryButton.Visibility = isWaiting ? Visibility.Visible : Visibility.Collapsed;
        AutoRunStopButton.Visibility = isWaiting ? Visibility.Visible : Visibility.Collapsed;
        AutoRunCancelButton.Visibility = current.Status == TimelineDotStatus.Running ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>一覧再構築後も選択中だったジョブIDを追従して表示インデックスを決める。</summary>
    public static int ResolveAutoRunDeskIndex(
        IReadOnlyList<TimelineDot> entries,
        string? selectedJobId,
        int fallbackIndex)
    {
        if (entries.Count == 0) return 0;
        if (!string.IsNullOrWhiteSpace(selectedJobId))
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (string.Equals(entries[i].JobId, selectedJobId, StringComparison.Ordinal))
                    return i;
            }
        }
        return fallbackIndex >= 0 && fallbackIndex < entries.Count ? fallbackIndex : 0;
    }

    private TimelineDot? CurrentAutoRunEntry()
    {
        if (_autoRunEntries.Count > 0 && _autoRunDeskIndex < _autoRunEntries.Count)
            return _autoRunEntries[_autoRunDeskIndex];
        return _timeline?.Dots.LastOrDefault(d => d.Status is TimelineDotStatus.Completed or TimelineDotStatus.Error or TimelineDotStatus.Skipped);
    }

    private void OnAutoRunPrev(object sender, RoutedEventArgs e)
    {
        if (_autoRunEntries.Count <= 1) return;
        _autoRunDeskIndex = (_autoRunDeskIndex - 1 + _autoRunEntries.Count) % _autoRunEntries.Count;
        _autoRunDeskJobId = _autoRunEntries[_autoRunDeskIndex].JobId;
        RefreshAutoRunDesk();
    }

    private void OnAutoRunNext(object sender, RoutedEventArgs e)
    {
        if (_autoRunEntries.Count <= 1) return;
        _autoRunDeskIndex = (_autoRunDeskIndex + 1) % _autoRunEntries.Count;
        _autoRunDeskJobId = _autoRunEntries[_autoRunDeskIndex].JobId;
        RefreshAutoRunDesk();
    }

    private void OnAutoRunDetail(object sender, RoutedEventArgs e)
    {
        var entry = CurrentAutoRunEntry();
        if (entry is not null) OpenDotDetail(entry);
    }

    private void OnAutoRunApprove(object sender, RoutedEventArgs e)
    {
        if (Schedule is null) return;
        var entry = CurrentAutoRunEntry();
        if (entry is null || entry.Status != TimelineDotStatus.WaitingApproval) return;
        AutoRunApproveButton.IsEnabled = false;
        try
        {
            var comment = AutoRunCommentBox.Text;
            AutoRunCommentBox.Text = "";
            Schedule.ApproveJob(entry.JobId, comment);
        }
        finally { AutoRunApproveButton.IsEnabled = true; }
    }

    private void OnAutoRunRetry(object sender, RoutedEventArgs e)
    {
        if (Schedule is null) return;
        var entry = CurrentAutoRunEntry();
        if (entry is null || entry.Status != TimelineDotStatus.WaitingApproval) return;
        AutoRunRetryButton.IsEnabled = false;
        try
        {
            var reason = AutoRunCommentBox.Text;
            AutoRunCommentBox.Text = "";
            Schedule.RewindJob(entry.JobId, 0, reason);
        }
        finally { AutoRunRetryButton.IsEnabled = true; }
    }

    private void OnAutoRunStop(object sender, RoutedEventArgs e)
    {
        if (Schedule is null) return;
        var entry = CurrentAutoRunEntry();
        if (entry is not null && entry.Status == TimelineDotStatus.WaitingApproval)
            Schedule.RejectApproval(entry.JobId);
    }

    private void OnAutoRunCancel(object sender, RoutedEventArgs e)
    {
        if (Schedule is null) return;
        var entry = CurrentAutoRunEntry();
        if (entry is not null && entry.Status == TimelineDotStatus.Running)
            Schedule.CancelRunningJob(entry.JobId);
    }

    private void OnTimelineMouseLeave(object sender, MouseEventArgs e)
    {
        if (TimelineCanvas.IsMouseCaptured) return;
        _timeline?.ClearScrub();
        RenderTimeline();
    }

    /// <summary>グループ別の円形サイクルウィンドウ(HITL)を開く。</summary>
    private void OpenScheduleCycle()
    {
        if (Schedule is null) return;
        if (_scheduleCycleWindow is not null)
        {
            _scheduleCycleWindow.Activate();
            return;
        }
        _scheduleCycleWindow = new ScheduleCycleWindow(
            Schedule,
            () => OnOpenSchedule(this, new RoutedEventArgs()),
            () =>
            {
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
            },
            OpenApprovalDetailByJobId) { Owner = this };
        _scheduleCycleWindow.Closed += (_, _) => _scheduleCycleWindow = null;
        _scheduleCycleWindow.Show();
    }

    private static (double Left, double Width) TimelineTrackBounds(double totalWidth)
    {
        const double pad = 10.0;
        return (pad, Math.Max(10, totalWidth - pad * 2));
    }

    /// <summary>1日の自動実行タイムライン(1本スリムバー)を描き直す。</summary>
    private void RenderTimeline()
    {
        if (_timeline is null) return;
        var canvas = TimelineCanvas;
        var width = canvas.ActualWidth;
        var height = canvas.ActualHeight;
        canvas.Children.Clear();
        TimelineNextDayButton.IsEnabled = _timeline.CanMoveNext;
        var status = _timeline.IsScrubbing
            ? _timeline.ScrubText
            : _timeline.IsToday
                ? $"自動実行予定 ({_timeline.NowText})"
                : $"履歴 {_timeline.DisplayDate:MM/dd} ({_timeline.Dots.Count}件)";
        TimelineStatusText.Text = status;
        TimelineStatusText.ToolTip = status;
        if (width <= 20 || height <= 8) return;

        var (left, trackW) = TimelineTrackBounds(width);
        var trackBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255));
        var tickBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255));

        // 6:00 / 12:00 / 18:00 の縦点線
        for (var h = 6; h <= 18; h += 6)
        {
            var tx = left + trackW * (h / 24.0);
            canvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = tx, Y1 = 3, X2 = tx, Y2 = height - 3,
                Stroke = tickBrush, StrokeThickness = 0.8, StrokeDashArray = new DoubleCollection { 2, 2 },
            });
        }

        // 1本のメイン線と全グループの●(近い位置に重なる場合は上下に少し段をズラす)
        var ly = height / 2.0;
        canvas.Children.Add(new System.Windows.Shapes.Line { X1 = left, Y1 = ly, X2 = left + trackW, Y2 = ly, Stroke = trackBrush, StrokeThickness = 1.5 });
        double? prevX = null;
        var clusterStep = 0;
        foreach (var dot in _timeline.Dots)
        {
            var cx = left + Math.Clamp(dot.Ratio * trackW, 6, trackW - 6);
            if (prevX.HasValue && Math.Abs(cx - prevX.Value) < 11.0)
                clusterStep = (clusterStep + 1) % 3;
            else
                clusterStep = 0;
            var offsetY = clusterStep switch { 1 => -4.5, 2 => 4.5, _ => 0.0 };
            DrawTimelineDot(canvas, dot, cx, ly + offsetY);
            prevX = cx;
        }

        // 現在時刻の縦線(今日表示のときのみ)
        if (_timeline.IsToday)
        {
            var nowX = left + Math.Clamp(_timeline.NowRatio * trackW, 0, trackW);
            canvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = nowX, Y1 = 2, X2 = nowX, Y2 = height - 2,
                Stroke = new SolidColorBrush(Color.FromRgb(248, 113, 113)),
                StrokeThickness = 1.5,
                IsHitTestVisible = false,
            });
        }

        // ユーザーが動かしている時間線(プレビュー: MouseMove時にChildren.Clearせず座標だけ更新する)
        var sx = left + Math.Clamp((_timeline.ScrubRatio ?? 0.0) * trackW, 0, trackW);
        _timelineScrubLine = new System.Windows.Shapes.Line
        {
            X1 = sx, Y1 = 2, X2 = sx, Y2 = height - 2,
            Stroke = new SolidColorBrush(Color.FromRgb(250, 204, 21)),
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 2, 2 },
            IsHitTestVisible = false,
            Visibility = _timeline.ScrubRatio.HasValue ? Visibility.Visible : Visibility.Collapsed,
        };
        canvas.Children.Add(_timelineScrubLine);
    }

    /// <summary>マウス移動時はタイムライン全体を再構築せず、プレビュー線と表示文言だけを更新する。</summary>
    private void UpdateTimelineScrubVisual(double left, double trackW, double ratio)
    {
        if (_timeline is null) return;
        TimelineStatusText.Text = _timeline.ScrubText;
        TimelineStatusText.ToolTip = _timeline.ScrubText;
        var nearby = _timeline.FindNearbyDots(ratio, 0.03);
        TimelineCanvas.ToolTip = nearby.Count > 0
            ? string.Join("\n", nearby.OrderBy(d => d.Time).Select(d => d.ToolTipText))
            : "●クリックで会話・詳細(重なった場合は一覧選択) / 空白クリックでループ設定を開きます";
        if (_timelineScrubLine is null) return;
        var sx = left + Math.Clamp(Math.Clamp(ratio, 0.0, 1.0) * trackW, 0, trackW);
        _timelineScrubLine.X1 = sx;
        _timelineScrubLine.X2 = sx;
        _timelineScrubLine.Visibility = Visibility.Visible;
    }

    private static void DrawTimelineDot(Canvas canvas, TimelineDot dot, double cx, double y)
    {
        var size = dot.Status is TimelineDotStatus.Running or TimelineDotStatus.WaitingApproval ? 13.0 : 11.0;
        var color = dot.Status switch
        {
            TimelineDotStatus.Completed => Color.FromRgb(34, 197, 94),
            TimelineDotStatus.Running => Color.FromRgb(56, 189, 248),
            TimelineDotStatus.WaitingApproval => Color.FromRgb(245, 158, 11),
            TimelineDotStatus.Error => Color.FromRgb(239, 68, 68),
            TimelineDotStatus.Skipped => Color.FromRgb(100, 116, 139),
            _ => Color.FromRgb(203, 213, 225),
        };
        var ellipse = new System.Windows.Shapes.Ellipse
        {
            Width = size,
            Height = size,
            Fill = new SolidColorBrush(color),
            Stroke = new SolidColorBrush(Color.FromArgb(180, 15, 23, 42)),
            StrokeThickness = 1.2,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(ellipse, cx - size / 2);
        Canvas.SetTop(ellipse, y - size / 2);
        canvas.Children.Add(ellipse);
    }

    /// <summary>「自動実行」が押されたとき。予約の窓を開く(閉じなくても会議を操作できる。開いていれば前に出す)。</summary>
    private void OnOpenSchedule(object sender, RoutedEventArgs e)
    {
        if (Schedule is null) return;
        if (_scheduleWindow is not null)
        {
            _scheduleWindow.Activate();
            return;
        }
        _scheduleWindow = new ScheduleWindow(Schedule) { Owner = this };
        _scheduleWindow.Closed += (_, _) => _scheduleWindow = null;
        _scheduleWindow.Show();
    }

    /// <summary>「設定」: 設定画面(配色テーマ・制限時間・イラストの表示・表示名)を開く。</summary>
    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var dlg = new SettingsWindow(vm, () => OnOpenAppearance(this, new RoutedEventArgs()), OpenLocations)
        {
            Owner = this,
        };
        dlg.ShowDialog();
    }

    /// <summary>「📁 場所…」が押されたとき。場所の設定ダイアログを開き、保存されたら次の起動から効くことを知らせる。</summary>
    private void OpenLocations()
    {
        if (LoadLocations is null || SaveLocations is null) return;
        var owner = OwnedWindows.OfType<SettingsWindow>().FirstOrDefault() as Window ?? this;
        var dlg = new LocationsWindow(LoadLocations(), SaveLocations) { Owner = owner };
        if (dlg.ShowDialog() == true)
            MessageBox.Show(owner, "保存しました。次の起動から効きます。", "場所の設定", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>「✏️ 名前変更…」が押されたとき。表示名の設定ダイアログを開く。</summary>
    private void OnOpenAppearance(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var dlg = new AppearanceWindow(vm.Appearance, vm.UpdateAppearance)
        {
            Owner = this,
        };
        dlg.ShowDialog();
    }

    /// <summary>
    /// 入力欄でキーが押されたとき。貼り付けのキー(Ctrl+V・Shift+Insert)なら、クリップボードの画像・ファイルを添付にする。
    /// 入力欄は、クリップボードに文字がないと貼り付けの命令自体を動かさないことがあるため、キーを直接受け取る。
    /// </summary>
    private void OnInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key; // 日本語入力がオンのとき
        if (!IsPasteGesture(key, Keyboard.Modifiers)) return;
        if (TryAttachFromClipboard()) e.Handled = true;
    }

    /// <summary>入力欄で貼り付け(右クリックの「貼り付け」など)が実行されたとき。画像・ファイルなら添付にする。</summary>
    private void OnInputPreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Paste) return;
        if (TryAttachFromClipboard()) e.Handled = true;
    }

    /// <summary>貼り付けのキー操作か(Ctrl+V または Shift+Insert)。</summary>
    /// <param name="key">押されたキー</param>
    /// <param name="modifiers">同時に押されている修飾キー</param>
    /// <returns>貼り付けのキーならtrue</returns>
    public static bool IsPasteGesture(Key key, ModifierKeys modifiers) =>
        (key == Key.V && modifiers == ModifierKeys.Control) ||
        (key == Key.Insert && modifiers == ModifierKeys.Shift);

    /// <summary>
    /// クリップボードに画像があれば会議フォルダへPNG保存して、ファイル(エクスプローラーでコピーしたもの)があればそのまま、添付一覧へ追加する。
    /// </summary>
    /// <returns>添付したらtrue(このときは文字の貼り付けをしない)。文字だけのときはfalse</returns>
    private bool TryAttachFromClipboard()
    {
        if (DataContext is not MainViewModel vm) return false;
        try
        {
            if (Clipboard.ContainsImage())
            {
                var image = Clipboard.GetImage();
                if (image is null) return false;
                var savedPath = ClipboardImageHelper.SavePngToMeetingFolder(image, vm.EnsureMeetingFolder());
                vm.AddAttachments(new[] { savedPath });
                return true;
            }
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList().Cast<string>().ToList();
                vm.AddAttachments(files);
                return files.Count > 0;
            }
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // ほかのアプリがクリップボードを使用中のときは、普通の貼り付けに任せる
        }
        return false;
    }

    /// <summary>ログのボタン(見出しの右)が押されたとき。いまの会議の log.md を既定アプリで開く(まだなければフォルダを開く)。</summary>
    private void OnOpenLogFile(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || string.IsNullOrWhiteSpace(vm.LogPath)) return;
        var fullPath = Path.GetFullPath(vm.LogPath);
        if (File.Exists(fullPath))
        {
            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
        }
        else
        {
            OnOpenLogFolder(sender, e);
        }
    }

    /// <summary>ログのボタンの右クリックで「保存先フォルダを開く」が選ばれたとき。いまの会議の保存先フォルダをエクスプローラーで開く。</summary>
    private void OnOpenLogFolder(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var logPath = vm.EnsureMeetingFolder();
        if (string.IsNullOrWhiteSpace(logPath)) return;
        var dir = Path.GetDirectoryName(Path.GetFullPath(logPath));
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
            catch (Exception)
            {
                // エクスプローラーの起動失敗時は何もしない
            }
        }
    }

    private bool _sidebarCollapsed;
    private GridLength _sidebarWidthBeforeCollapse;

    /// <summary>左のメンバー欄を縮める / 元の幅に戻す。縮める前の幅を覚えておき、広げるときに戻す。</summary>
    /// <param name="sender">押されたボタン。</param>
    /// <param name="e">イベント引数。</param>
    private void OnToggleSidebar(object sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        if (_sidebarCollapsed)
        {
            _sidebarWidthBeforeCollapse = SidebarColumn.Width;
            SidebarColumn.MinWidth = 0;
            SidebarColumn.Width = new GridLength(0);
            SidebarPanel.Visibility = Visibility.Collapsed;
            SidebarSplitter.Visibility = Visibility.Collapsed;
        }
        else
        {
            SidebarColumn.MinWidth = 200;
            SidebarColumn.Width = _sidebarWidthBeforeCollapse;
            SidebarPanel.Visibility = Visibility.Visible;
            SidebarSplitter.Visibility = Visibility.Visible;
        }
        SidebarToggleButton.Content = _sidebarCollapsed ? "" : "";
        SidebarToggleButton.ToolTip = _sidebarCollapsed ? "左のメンバー欄を広げます" : "左のメンバー欄を縮めます";
    }

    /// <summary>独自タイトルバーの「最小化」ボタン。</summary>
    private void OnMinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    /// <summary>独自タイトルバーの「最大化 / 元に戻す」ボタン。</summary>
    private void OnMaximizeRestoreWindow(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>独自タイトルバーの「閉じる」ボタン。</summary>
    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    // 発言のリスト(まとめて見る・各AIの列)のスクロール部分
    private readonly ScrollViewer[] _scrollers;

    // 各スクロール欄が「いま一番下に追従する状態か」を覚える(上へ動かしたらOFF、下端まで戻したらON)
    private readonly Dictionary<ScrollViewer, bool> _pinnedToBottom = new();

    private IEnumerable<ScrollViewer> Scrollers => _scrollers;

    private void PinToBottom(ScrollViewer scroller)
    {
        _pinnedToBottom[scroller] = true;
        scroller.ScrollToEnd();
    }

    private void OnScrollerPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta > 0 && sender is ScrollViewer scroller) _pinnedToBottom[scroller] = false;
    }

    private void OnScrollerPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.PageUp or Key.Home or Key.Up && sender is ScrollViewer scroller)
            _pinnedToBottom[scroller] = false;
    }

    /// <summary>発言のリスト(ItemsControl)のテンプレートの中から、スクロール部分を取り出す。</summary>
    /// <param name="list">発言のリスト</param>
    /// <returns>スクロール部分</returns>
    private static ScrollViewer ScrollerOf(ItemsControl list)
    {
        list.ApplyTemplate();
        return (ScrollViewer)list.Template.FindName("PART_Scroll", list);
    }

    /// <summary>一番下を見ていたなら、文字が増えても(返答が流れてきても)、一番下に付いていく。</summary>
    private void StickToBottom(object sender, ScrollChangedEventArgs e)
    {
        var scroller = (ScrollViewer)sender;
        var pinned = _pinnedToBottom.GetValueOrDefault(scroller, true);
        var (nextPinned, shouldScroll) = UpdateScrollFollowState(
            pinned,
            e.VerticalOffset, e.VerticalChange,
            e.ViewportHeight, e.ViewportHeightChange,
            e.ExtentHeight, e.ExtentHeightChange);
        _pinnedToBottom[scroller] = nextPinned;
        if (shouldScroll)
        {
            scroller.ScrollToEnd();
            // Markdown吹き出しや画像のレイアウト確定後に高さが伸びた分も末尾まで追従させる
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (_pinnedToBottom.GetValueOrDefault(scroller, true)) scroller.ScrollToEnd();
            }));
        }
    }

    /// <summary>スクロール変化を受けて「一番下への追従状態」と「いま一番下へ送るべきか」を決める。</summary>
    public static (bool NextPinned, bool ShouldScrollToEnd) UpdateScrollFollowState(
        bool isPinned,
        double verticalOffset, double verticalChange,
        double viewportHeight, double viewportHeightChange,
        double extentHeight, double extentHeightChange)
    {
        // 高さが縮んだ(extentHeightChange < 0)結果のオフセット減少はユーザーの上スクロールではないため追従を切らない
        if (verticalChange < 0 && extentHeightChange >= 0) return (false, false);

        if (!isPinned)
        {
            // 追従が切れている間は、高さ再計算による位置補正では追従に戻さない。
            // ユーザー操作で下端まで戻ったときだけ追従を再開する。
            var atBottom = extentHeightChange == 0
                && verticalChange > 0
                && verticalOffset + viewportHeight >= extentHeight - BottomTolerance;
            return (atBottom, false);
        }

        if (extentHeightChange <= 0) return (true, false);

        var shouldStick = ShouldStickToBottom(
            verticalOffset, verticalChange,
            viewportHeight, viewportHeightChange,
            extentHeight, extentHeightChange);
        return (shouldStick, shouldStick);
    }

    /// <summary>自動追従して一番下へスクロールすべきか判定する(上方向スクロール中は引き戻さない)。</summary>
    public static bool ShouldStickToBottom(
        double verticalOffset, double verticalChange,
        double viewportHeight, double viewportHeightChange,
        double extentHeight, double extentHeightChange)
    {
        if (extentHeightChange <= 0) return false;
        if (verticalChange < 0) return false;
        var previousBottom = (verticalOffset - verticalChange) + (viewportHeight - viewportHeightChange);
        var previousExtent = extentHeight - extentHeightChange;
        return previousBottom >= previousExtent - BottomTolerance;
    }

    /// <summary>あなたが発言したときは、見ている位置にかかわらず、一番下へ移る。</summary>
    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add) return;
        if (e.NewItems?.OfType<MessageViewModel>().Any(m => m.IsUser) != true) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            foreach (var scroller in Scrollers) PinToBottom(scroller);
        }));
    }

    private void OnOpenChatSearch(object sender, RoutedEventArgs e) => OpenAndFocusChatSearch();

    private void OpenAndFocusChatSearch()
    {
        if (DataContext is not MainViewModel vm) return;
        vm.OpenChatSearch();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            ChatSearchBox.Focus();
            ChatSearchBox.SelectAll();
        }));
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            OpenAndFocusChatSearch();
            return;
        }
        if (key == Key.Escape && DataContext is MainViewModel vm && vm.IsChatSearchOpen)
        {
            e.Handled = true;
            vm.CloseChatSearch();
            Input.Focus();
        }
    }

    private void OnChatSearchBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key == Key.Enter)
        {
            e.Handled = true;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) vm.PrevSearchMatch();
            else vm.NextSearchMatch();
        }
        else if (key == Key.Escape)
        {
            e.Handled = true;
            vm.CloseChatSearch();
            Input.Focus();
        }
    }

    private void OnScrollToMessageRequested(MessageViewModel target)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (DataContext is not MainViewModel vm) return;
            if (vm.IsTimelineView)
            {
                ScrollMessageIntoView(ChatList, target);
                return;
            }
            foreach (var list in new[] { ClaudeList, GeminiList, ChappyList })
            {
                if (list.Items.Contains(target))
                {
                    ScrollMessageIntoView(list, target);
                    break;
                }
            }
        }));
    }

    private void ScrollMessageIntoView(ItemsControl list, MessageViewModel target)
    {
        var index = list.Items.IndexOf(target);
        if (index < 0) return;
        var scroller = ScrollerOf(list);
        _pinnedToBottom[scroller] = false;
        var panel = FindVisualChild<VirtualizingStackPanel>(list);
        panel?.BringIndexIntoViewPublic(index);
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }
}
