using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Views;

/// <summary>タイムライン上の●や自動実行窓口から開く、自動実行1件の会話・状態詳細ウィンドウ。</summary>
public partial class ScheduleDotDetailWindow : Window
{
    /// <summary>詳細ウィンドウに表示する1発言分の行モデル（ストリーミング中の差分更新に対応）。</summary>
    public sealed class DetailEntry : INotifyPropertyChanged
    {
        private string _speakerName;
        private string _timeText;
        private string _body;

        public DetailEntry(string speakerName, string timeText, string body)
        {
            _speakerName = speakerName;
            _timeText = timeText;
            _body = body;
        }

        public string SpeakerName
        {
            get => _speakerName;
            private set => SetField(ref _speakerName, value, nameof(SpeakerName));
        }

        public string TimeText
        {
            get => _timeText;
            private set => SetField(ref _timeText, value, nameof(TimeText));
        }

        public string Body
        {
            get => _body;
            private set => SetField(ref _body, value, nameof(Body));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>変更があった項目だけ通知して再描画コストを抑える。</summary>
        public void Update(string speakerName, string timeText, string body)
        {
            SpeakerName = speakerName;
            TimeText = timeText;
            Body = body;
        }

        private void SetField(ref string field, string value, string propertyName)
        {
            if (string.Equals(field, value, StringComparison.Ordinal)) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    private readonly TimelineDot _dot;
    private readonly ScheduleViewModel _schedule;
    private readonly MeetingRooms? _rooms;
    private readonly Action _openCycle;
    private readonly ObservableCollection<DetailEntry> _entries = new();
    private readonly HashSet<MessageViewModel> _subscribedMessages = new();
    private readonly Dictionary<MessageViewModel, DetailEntry> _entryByMessage = new();
    private MainViewModel? _liveRoom;
    private bool _isClosed;

    /// <summary>自動実行の詳細ウィンドウを作成する。</summary>
    public ScheduleDotDetailWindow(
        TimelineDot dot,
        ScheduleViewModel schedule,
        MeetingRooms? rooms,
        Action openCycle)
    {
        _dot = dot;
        _schedule = schedule;
        _rooms = rooms;
        _openCycle = openCycle;
        InitializeComponent();

        MessagesList.ItemsSource = _entries;
        PopulateHeader();
        LoadMessages();
        UpdateActionButtons();

        _schedule.TimelineChanged += OnTimelineChanged;
        Closed += OnWindowClosed;
    }

    private void PopulateHeader()
    {
        var group = string.IsNullOrWhiteSpace(_dot.GroupName) ? "未分類" : _dot.GroupName;
        TitleText.Text = _dot.JobName;
        StatusBadgeText.Text = CurrentStatusLabel();
        var note = string.IsNullOrWhiteSpace(_dot.Note) ? "" : $" ・ {_dot.Note}";
        MetaText.Text = $"[{group}] {_dot.Time:yyyy/MM/dd HH:mm}{note}";
    }

    private string CurrentStatusLabel()
    {
        if (_schedule.WaitingApprovals.Any(a => a.JobId == _dot.JobId))
            return "⏸ 確認待ち(HITL)";
        if (_schedule.Items.FirstOrDefault(i => i.Job.Id == _dot.JobId)?.IsRunning == true)
            return "▶ 実行中";
        return _dot.StatusLabel;
    }

    private void LoadMessages()
    {
        if (_isClosed) return;
        DetachLiveRoom();
        _entries.Clear();

        _liveRoom = _rooms?.FindRunningRoom(_dot.JobId) ?? _rooms?.FindByLogPath(_dot.LogPath);
        if (_liveRoom is not null)
        {
            _liveRoom.Messages.CollectionChanged += OnLiveMessagesChanged;
            SyncLiveMessages();
            if (_entries.Count > 0) return;
        }

        if (!string.IsNullOrWhiteSpace(_dot.LogPath))
        {
            var folder = Path.GetDirectoryName(_dot.LogPath);
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                var state = MeetingStore.LoadState(folder);
                foreach (var entry in state.Entries)
                {
                    var speaker = Participants.Get(entry.SpeakerId);
                    _entries.Add(new DetailEntry(speaker.DisplayName, entry.Time.ToString("HH:mm"), entry.Text));
                }
            }
        }

        UpdateEmptyHint();
    }

    private void SyncLiveMessages()
    {
        if (_isClosed || _liveRoom is null) return;
        var messages = _liveRoom.Messages;
        var currentSet = new HashSet<MessageViewModel>(messages);

        // 削除されたメッセージの購読解除と表示行除去
        foreach (var oldMsg in _subscribedMessages.Where(m => !currentSet.Contains(m)).ToList())
        {
            oldMsg.PropertyChanged -= OnLiveMessagePropertyChanged;
            _subscribedMessages.Remove(oldMsg);
            if (_entryByMessage.Remove(oldMsg, out var removedEntry))
                _entries.Remove(removedEntry);
        }

        // 既存行は差分更新し、新規行だけ差し込む（スクロール位置を保つため全消ししない）
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (_subscribedMessages.Add(m))
                m.PropertyChanged += OnLiveMessagePropertyChanged;

            var timeText = m.Time.ToString("HH:mm");
            if (_entryByMessage.TryGetValue(m, out var entry))
            {
                entry.Update(m.DisplayName, timeText, m.Text);
                var currentIndex = _entries.IndexOf(entry);
                if (currentIndex >= 0 && currentIndex != i)
                    _entries.Move(currentIndex, i);
            }
            else
            {
                entry = new DetailEntry(m.DisplayName, timeText, m.Text);
                _entryByMessage[m] = entry;
                if (i < _entries.Count)
                    _entries.Insert(i, entry);
                else
                    _entries.Add(entry);
            }
        }
        UpdateEmptyHint();
    }

    private void UpdateEmptyHint()
    {
        if (_entries.Count > 0)
        {
            EmptyHintText.Visibility = Visibility.Collapsed;
            return;
        }
        EmptyHintText.Text = !string.IsNullOrWhiteSpace(_dot.Note)
            ? _dot.Note
            : _dot.Status == TimelineDotStatus.Scheduled
                ? "この予定はまだ実行されていません。"
                : "表示できる会話ログがありません。";
        EmptyHintText.Visibility = Visibility.Visible;
    }

    private void UpdateActionButtons()
    {
        var isWaiting = _schedule.WaitingApprovals.Any(a => a.JobId == _dot.JobId);
        var isRunning = _schedule.Items.FirstOrDefault(i => i.Job.Id == _dot.JobId)?.IsRunning == true;

        ApprovalCommentPanel.Visibility = isWaiting ? Visibility.Visible : Visibility.Collapsed;
        ApproveHitlButton.Visibility = isWaiting ? Visibility.Visible : Visibility.Collapsed;
        RetryHitlButton.Visibility = isWaiting ? Visibility.Visible : Visibility.Collapsed;
        RewindPrevHitlButton.Visibility = isWaiting && _schedule.CanRewindPrevious(_dot.JobId) ? Visibility.Visible : Visibility.Collapsed;
        StopHitlButton.Visibility = isWaiting ? Visibility.Visible : Visibility.Collapsed;
        CancelRunButton.Visibility = isRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLiveMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_isClosed || _liveRoom is null) return;
            SyncLiveMessages();
        });
    }

    private void OnLiveMessagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MessageViewModel.Text)) return;
        if (sender is not MessageViewModel m) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_isClosed || _liveRoom is null) return;
            if (_entryByMessage.TryGetValue(m, out var entry))
                entry.Update(m.DisplayName, m.Time.ToString("HH:mm"), m.Text);
            else
                SyncLiveMessages();
        });
    }

    private void OnTimelineChanged()
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_isClosed) return;
            PopulateHeader();
            UpdateActionButtons();
            if (_entries.Count == 0 && _liveRoom is null) LoadMessages();
        });
    }

    private void OnApproveHitl(object sender, RoutedEventArgs e)
    {
        ApproveHitlButton.IsEnabled = false;
        try
        {
            _schedule.ApproveJob(_dot.JobId, ApprovalCommentBox.Text);
            Close();
        }
        finally
        {
            ApproveHitlButton.IsEnabled = true;
        }
    }

    private void OnRetryHitl(object sender, RoutedEventArgs e)
    {
        RetryHitlButton.IsEnabled = false;
        try
        {
            _schedule.RewindJob(_dot.JobId, 0, ApprovalCommentBox.Text);
            Close();
        }
        finally
        {
            RetryHitlButton.IsEnabled = true;
        }
    }

    private void OnRewindPrevHitl(object sender, RoutedEventArgs e)
    {
        RewindPrevHitlButton.IsEnabled = false;
        try
        {
            _schedule.RewindJob(_dot.JobId, -1, ApprovalCommentBox.Text);
            Close();
        }
        finally
        {
            RewindPrevHitlButton.IsEnabled = true;
        }
    }

    private void OnStopHitl(object sender, RoutedEventArgs e)
    {
        _schedule.RejectApproval(_dot.JobId);
        Close();
    }

    private void OnCancelRun(object sender, RoutedEventArgs e)
    {
        _schedule.CancelRunningJob(_dot.JobId);
        UpdateActionButtons();
    }

    private void OnOpenCycle(object sender, RoutedEventArgs e) => _openCycle();

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void DetachLiveRoom()
    {
        foreach (var m in _subscribedMessages)
            m.PropertyChanged -= OnLiveMessagePropertyChanged;
        _subscribedMessages.Clear();
        _entryByMessage.Clear();
        if (_liveRoom is null) return;
        _liveRoom.Messages.CollectionChanged -= OnLiveMessagesChanged;
        _liveRoom = null;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _schedule.TimelineChanged -= OnTimelineChanged;
        DetachLiveRoom();
    }
}
