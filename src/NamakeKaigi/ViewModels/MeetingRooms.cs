using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using NamakeKaigi.Models;

namespace NamakeKaigi.ViewModels;

/// <summary>
/// 会議室(タブ)の一覧。部屋ごとに別の会議(別のCLIの会話)を持ち、別の話題を同時に進められる。
/// 起動時は1部屋。上限は設定ファイルで決める。画面は、いま選ばれている部屋の MainViewModel を映す。
/// </summary>
public sealed class MeetingRooms : ViewModelBase
{
    /// <summary>自動実行(予約)の部屋を同時に保持する既定の上限。</summary>
    public const int DefaultMaxScheduledRooms = 5;

    private readonly Func<MainViewModel> _createRoom;
    private readonly int _maxRooms;
    private readonly int _maxScheduledRooms;
    private readonly Dictionary<string, MainViewModel> _runningJobRooms = new();
    private MainViewModel _current;
    private bool _syncing;

    /// <summary>部屋の一覧を作り、最初の1部屋を開く。</summary>
    /// <param name="createRoom">新しい部屋(会議室1つ分の画面の状態)を作る関数</param>
    /// <param name="maxRooms">手動で同時に開ける部屋の上限(1未満は1にそろえる)</param>
    /// <param name="maxScheduledRooms">自動実行で同時に保持する部屋の上限(1未満は1にそろえる)</param>
    public MeetingRooms(Func<MainViewModel> createRoom, int maxRooms, int maxScheduledRooms = DefaultMaxScheduledRooms)
    {
        _createRoom = createRoom;
        _maxRooms = Math.Max(1, maxRooms);
        _maxScheduledRooms = Math.Max(1, maxScheduledRooms);
        AddRoomCommand = new RelayCommand(AddRoom, () => CanAddRoom);
        _current = Attach(createRoom());
        Items.Add(_current);
        SyncTabItems();
        RefreshCurrentMarks();
    }

    /// <summary>開いているすべての部屋(自動実行の裏部屋を含む)。</summary>
    public ObservableCollection<MainViewModel> Items { get; } = new();

    /// <summary>会議室タブバーに表示する部屋(自動実行の裏部屋を除いた人間用の会議室)。</summary>
    public ObservableCollection<MainViewModel> TabItems { get; } = new();

    /// <summary>いま画面に映している部屋。</summary>
    public MainViewModel Current => _current;

    /// <summary>画面に映す部屋が変わったときに起きる(画面は、これで表示する部屋を差し替える)。</summary>
    public event Action<MainViewModel>? CurrentChanged;

    /// <summary>部屋を1つ増やす命令。</summary>
    public ICommand AddRoomCommand { get; }

    /// <summary>手動の部屋を増やせるか(手動部屋の数が上限に達していなければtrue)。</summary>
    public bool CanAddRoom => Items.Count(r => !r.IsScheduledRoom) < _maxRooms;

    /// <summary>部屋を閉じられるか(タブバー上の最後の1部屋は閉じない)。</summary>
    public bool CanCloseRoom => TabItems.Count > 1;

    /// <summary>新しい部屋を開いて、そこへ移る(上限なら何もしない)。</summary>
    public void AddRoom()
    {
        if (!CanAddRoom) return;
        var room = Attach(_createRoom());
        room.RoomTitle = NextTitle();
        Items.Add(room);
        SyncTabItems();
        NotifyCountChanged();
        Select(room);
    }

    /// <summary>
    /// 過去の会議を開く先の部屋を用意する。
    /// すでに同じ会議が開かれていればそのタブへ切り替え、今の部屋が未使用ならそのまま使い、会話済みなら新しいタブを追加する。
    /// </summary>
    /// <param name="folderPath">開く過去の会議フォルダ</param>
    /// <param name="checkAlreadyOpen">すでに開かれているタブを優先して切り替えるならtrue(要約引き継ぎで新会議を作るときはfalse)</param>
    public (MainViewModel? Room, bool AlreadyOpen, bool BlockedByLimit, bool AddedNewTab) PrepareRoomForPastMeeting(
        string? folderPath,
        bool checkAlreadyOpen = true)
    {
        if (checkAlreadyOpen && !string.IsNullOrWhiteSpace(folderPath))
        {
            var normalized = System.IO.Path.GetFullPath(folderPath.TrimEnd('\\', '/'));
            var existing = TabItems.FirstOrDefault(r =>
            {
                if (string.IsNullOrWhiteSpace(r.LogPath)) return false;
                var dir = System.IO.Path.GetDirectoryName(r.LogPath);
                return !string.IsNullOrWhiteSpace(dir)
                    && string.Equals(System.IO.Path.GetFullPath(dir.TrimEnd('\\', '/')), normalized, StringComparison.OrdinalIgnoreCase);
            });
            if (existing is not null)
            {
                Select(existing);
                return (existing, true, false, false);
            }
        }

        if (!_current.HasConversationStarted)
            return (_current, false, false, false);

        if (!CanAddRoom)
            return (null, false, true, false);

        AddRoom();
        return (_current, false, false, true);
    }

    /// <summary>
    /// 予約の実行のために、新しい部屋を開く。いま見ている画面は切り替えない(入力中の文字や、読んでいる会議を邪魔しないため)。
    /// 自動実行用の枠が上限のときは、予約で開いた部屋のうち、返答待ちでなく、いま画面に映していない一番古い部屋を閉じて、場所を空ける。
    /// </summary>
    /// <param name="title">部屋の名前</param>
    /// <returns>開いた部屋(場所を空けられなければnull)</returns>
    public MainViewModel? OpenScheduledRoom(string title)
    {
        if (Items.Count(r => r.IsScheduledRoom) >= _maxScheduledRooms)
        {
            var old = Items.FirstOrDefault(r => r.IsScheduledRoom && !r.IsBusy && !ReferenceEquals(r, _current));
            if (old is null) return null;
            Close(old);
        }
        var room = Attach(_createRoom());
        room.RoomTitle = title;
        room.IsScheduledRoom = true;
        Items.Add(room);
        NotifyCountChanged();
        return room;
    }

    /// <summary>
    /// 予約1件を、新しい部屋で実行して、結果を履歴の1行にして返す。部屋を開けないときは、実行せず「見送り」にする。
    /// </summary>
    /// <param name="job">実行する予約</param>
    /// <param name="scheduledAt">予定の時刻(手動ならいまの時刻)</param>
    /// <param name="manual">手動の「今すぐ実行」ならtrue</param>
    /// <param name="clock">いまの時刻を返す関数(試験で差し替える)</param>
    /// <returns>履歴に残す1行</returns>
    public async Task<ScheduleRunRecord> RunScheduledAsync(ScheduledJob job, DateTime scheduledAt, bool manual,
        Func<DateTime> clock) =>
        (await RunScheduledWithReplyAsync(job, scheduledAt, manual, clock)).Record;

    /// <summary>
    /// 予約1件を、新しい部屋で実行して、結果レコードと最後のAI返答を返す。部屋を開けないときは「見送り」にする。
    /// </summary>
    /// <param name="job">実行する予約</param>
    /// <param name="scheduledAt">予定の時刻(手動ならいまの時刻)</param>
    /// <param name="manual">手動の「今すぐ実行」ならtrue</param>
    /// <param name="clock">いまの時刻を返す関数(試験で差し替える)</param>
    /// <returns>履歴レコードと最後のAI返答本文</returns>
    public async Task<(ScheduleRunRecord Record, string? LastReply)> RunScheduledWithReplyAsync(
        ScheduledJob job, DateTime scheduledAt, bool manual, Func<DateTime> clock)
    {
        var started = clock();
        var room = OpenScheduledRoom($"自動 {job.Name} {scheduledAt:HHmm}");
        if (room is null)
            return (new ScheduleRunRecord(job.Id, job.Name, scheduledAt, started, clock(), ScheduleRunRecord.Skipped,
                $"自動実行の会議室が上限({_maxScheduledRooms}部屋)で、閉じてよい完了済みの部屋もないため、見送りました。", manual, ""), null);
        ScheduleOutcome outcome;
        lock (_runningJobRooms) _runningJobRooms[job.Id] = room;
        try
        {
            outcome = await room.RunScheduledAsync(job);
        }
        catch (Exception ex)
        {
            outcome = new ScheduleOutcome(false, ex.Message);
        }
        finally
        {
            lock (_runningJobRooms) _runningJobRooms.Remove(job.Id);
        }
        var record = new ScheduleRunRecord(job.Id, job.Name, scheduledAt, started, clock(),
            outcome.Ok ? ScheduleRunRecord.Ok : ScheduleRunRecord.Error, outcome.Note, manual, room.LogPath);
        return (record, outcome.LastReply);
    }

    /// <summary>指定したログパスの会議室が開いていれば、その部屋を選択して切り替える。</summary>
    /// <param name="logPath">会議室のログファイルパス</param>
    /// <returns>該当する部屋を見つけて切り替えたらtrue</returns>
    public bool SelectByLogPath(string? logPath)
    {
        var room = FindByLogPath(logPath);
        if (room is null) return false;
        Select(room);
        return true;
    }

    /// <summary>指定した予約を実行中の会議室があれば返す(なければnull)。</summary>
    /// <param name="jobId">予約の識別名</param>
    public MainViewModel? FindRunningRoom(string jobId)
    {
        lock (_runningJobRooms) return _runningJobRooms.TryGetValue(jobId, out var room) ? room : null;
    }

    /// <summary>指定したログパスの会議室が開いていれば返す(なければnull)。</summary>
    /// <param name="logPath">会議室のログファイルパス</param>
    public MainViewModel? FindByLogPath(string? logPath)
    {
        if (string.IsNullOrWhiteSpace(logPath)) return null;
        return Items.FirstOrDefault(r => string.Equals(r.LogPath, logPath, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>指定した予約を実行中の会議室があれば、そのAI応答を即座に中断する。</summary>
    /// <param name="jobId">中断する予約の識別名</param>
    /// <returns>実行中の部屋を中断できたらtrue</returns>
    public bool CancelRunningJob(string jobId)
    {
        MainViewModel? room;
        lock (_runningJobRooms) _runningJobRooms.TryGetValue(jobId, out room);
        if (room is null) return false;
        room.CancelPending();
        return true;
    }

    /// <summary>その部屋へ移る。</summary>
    /// <param name="room">移る部屋(一覧にない部屋は無視)</param>
    public void Select(MainViewModel room)
    {
        if (!Items.Contains(room) || ReferenceEquals(room, _current)) return;
        _current.TriggerSummarySave();
        _current = room;
        RefreshCurrentMarks();
        Raise(nameof(Current));
        CurrentChanged?.Invoke(room);
    }

    /// <summary>タブの並び順を入れ替える(ドラッグ＆ドロップ用)。現在の部屋や会話状態はそのまま保つ。</summary>
    /// <param name="source">動かす部屋</param>
    /// <param name="target">移動先の位置にある部屋</param>
    public void Move(MainViewModel source, MainViewModel target)
    {
        if (ReferenceEquals(source, target)) return;
        var from = Items.IndexOf(source);
        var to = Items.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return;
        Items.Move(from, to);
        SyncTabItems();
    }

    /// <summary>その部屋を閉じる(返答待ちを止め、裏のCLIを終わらせる)。タブバー上の最後の1部屋は閉じない。</summary>
    /// <param name="room">閉じる部屋</param>
    public void Close(MainViewModel room)
    {
        var canClose = room.IsScheduledRoom ? Items.Count > 1 : CanCloseRoom;
        if (!canClose || !Items.Contains(room)) return;
        var index = Items.IndexOf(room);
        var tabIndex = TabItems.IndexOf(room);
        var wasCurrent = ReferenceEquals(room, _current);
        room.CloseRoom();
        Items.Remove(room);
        SyncTabItems();
        room.PropertyChanged -= OnRoomPropertyChanged;
        room.AppearanceUpdated -= OnAppearanceUpdated;
        room.SummaryUpdated -= OnSummaryUpdated;
        room.Rooms = null;
        NotifyCountChanged();
        if (wasCurrent)
        {
            var next = !room.IsScheduledRoom && TabItems.Count > 0
                ? TabItems[Math.Min(Math.Max(0, tabIndex), TabItems.Count - 1)]
                : Items[Math.Min(index, Items.Count - 1)];
            Select(next);
        }
    }

    /// <summary>人間用の会議室タブ一覧(TabItems)を Items と同期する。</summary>
    private void SyncTabItems()
    {
        var desired = Items.Where(r => !r.IsScheduledRoom).ToList();
        for (var i = TabItems.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(TabItems[i])) TabItems.RemoveAt(i);
        }
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < TabItems.Count && ReferenceEquals(TabItems[i], desired[i])) continue;
            var existing = TabItems.IndexOf(desired[i]);
            if (existing >= 0) TabItems.Move(existing, i);
            else TabItems.Insert(i, desired[i]);
        }
    }

    /// <summary>部屋を一覧につなぐ(部屋が一覧を参照できるようにし、テーマ・表示名の変更を見張る)。</summary>
    private MainViewModel Attach(MainViewModel room)
    {
        room.Rooms = this;
        room.PropertyChanged += OnRoomPropertyChanged;
        room.AppearanceUpdated += OnAppearanceUpdated;
        room.SummaryUpdated += OnSummaryUpdated;
        return room;
    }

    /// <summary>まだ使われていない一番小さい番号で、部屋の名前を作る(例: 会議室2)。</summary>
    private string NextTitle()
    {
        var n = 1;
        while (Items.Any(r => r.RoomTitle == $"会議室{n}")) n++;
        return $"会議室{n}";
    }

    /// <summary>どの部屋が選ばれているかの印を、すべての部屋に伝える。</summary>
    private void RefreshCurrentMarks()
    {
        foreach (var room in Items) room.NotifyCurrentRoomChanged();
    }

    /// <summary>部屋の数が変わったことを、追加・閉じるボタンに伝える。</summary>
    private void NotifyCountChanged()
    {
        Raise(nameof(CanAddRoom));
        Raise(nameof(CanCloseRoom));
        ((RelayCommand)AddRoomCommand).RaiseCanExecuteChanged();
        foreach (var room in Items) room.NotifyCurrentRoomChanged();
    }

    /// <summary>配色テーマは画面全体で1つなので、ある部屋で変えたら、ほかの部屋にも合わせる。</summary>
    private void OnRoomPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_syncing || e.PropertyName != nameof(MainViewModel.SelectedThemeId) || sender is not MainViewModel changed) return;
        _syncing = true;
        try
        {
            foreach (var room in Items.Where(r => !ReferenceEquals(r, changed))) room.SyncTheme(changed.SelectedThemeId);
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>簡易表示モード・表示名も画面全体で1つなので、ある部屋で変えたら、ほかの部屋にも合わせる。</summary>
    private void OnAppearanceUpdated(MainViewModel changed, Models.AppearanceSettings appearance)
    {
        foreach (var room in Items.Where(r => !ReferenceEquals(r, changed))) room.SyncAppearance(appearance);
    }

    /// <summary>要約設定も画面全体で1つなので、ある部屋で変えたら、ほかの部屋にも合わせる。</summary>
    private void OnSummaryUpdated(MainViewModel changed, Models.SummarySettings summary)
    {
        foreach (var room in Items.Where(r => !ReferenceEquals(r, changed))) room.SyncSummarySettings(summary);
    }
}
