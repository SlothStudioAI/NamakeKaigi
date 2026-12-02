using System.Collections.ObjectModel;
using NamakeKaigi.Models;
using NamakeKaigi.Services;

namespace NamakeKaigi.ViewModels;

/// <summary>編集窓の「相手」の選択肢1つ。</summary>
/// <param name="Id">識別名(claude / gemini / chappy)</param>
/// <param name="Label">画面に出す名前</param>
public sealed record AgentChoice(string Id, string Label);

/// <summary>編集窓の「モデル」の選択肢1つ。</summary>
/// <param name="Value">予約に書く値(null=ふだんの設定のまま / 空文字=指定なし / モデル名)</param>
/// <param name="Label">画面に出す名前</param>
public sealed record ModelChoice(string? Value, string Label);

/// <summary>編集窓の「次の予約(連鎖先)」の選択肢1つ。</summary>
/// <param name="Id">予約の識別名(空文字=連鎖なし)</param>
/// <param name="Label">画面に出す名前</param>
public sealed record NextJobChoice(string Id, string Label);

/// <summary>
/// 予約の追加・編集の窓の状態。入力の検査(名前・cron式・本文)と、cron式の「次の3回」の表示を持つ。
/// 保存は、窓を開いた側が Build() の結果を受け取って行う。
/// </summary>
public sealed class ScheduleEditViewModel : ViewModelBase
{
    /// <summary>「次の何回分」を見せるか。</summary>
    private const int PreviewCount = 3;

    private readonly ScheduledJob? _original;
    private readonly Func<DateTime> _clock;
    private readonly Func<string, IReadOnlyList<ModelOption>> _modelOptionsFor;
    private readonly IReadOnlyList<ScheduledJob> _allJobs;
    private string _name;
    private string _cron;
    private string _prompt;
    private string _selectedAgentId;
    private string _selectedLevelId;
    private ModelChoice _selectedModel;
    private string _cronPreview = "";
    private string _group;
    private string _nextJobId;
    private int _delayMinutes;
    private bool _requireApproval;

    /// <summary>編集の状態を作る。</summary>
    /// <param name="original">編集する予約(新しく足すならnull)</param>
    /// <param name="clock">いまの時刻を返す関数(「次の3回」の計算に使う)</param>
    /// <param name="modelOptionsFor">相手の識別名から、選べるモデルの一覧を返す関数</param>
    /// <param name="resolveAgentName">相手の識別名から表示名を返す関数(省略時は既定の表記)</param>
    /// <param name="existingGroups">既存のグループ名一覧(選択肢用)</param>
    /// <param name="otherJobs">連鎖先に選べる他の予約一覧(Idと名前)</param>
    /// <param name="allJobs">輪のHITL検証に使う全体一覧(省略時は空)</param>
    public ScheduleEditViewModel(ScheduledJob? original, Func<DateTime> clock,
        Func<string, IReadOnlyList<ModelOption>> modelOptionsFor,
        Func<string, string>? resolveAgentName = null,
        IReadOnlyList<string>? existingGroups = null,
        IReadOnlyList<(string Id, string Name)>? otherJobs = null,
        IReadOnlyList<ScheduledJob>? allJobs = null)
    {
        _original = original;
        _clock = clock;
        _modelOptionsFor = modelOptionsFor;
        _allJobs = allJobs ?? Array.Empty<ScheduledJob>();
        var resolve = resolveAgentName ?? (id => Participants.Get(id).DisplayName);
        AgentOptions = Participants.StandardAis.Append(Participants.AgyClaude)
            .Select(p => new AgentChoice(p.Id, resolve(p.Id)))
            .ToList();
        GroupOptions = (existingGroups ?? Array.Empty<string>())
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Distinct()
            .OrderBy(g => g)
            .ToList();
        var nextChoices = new List<NextJobChoice> { new("", "(連鎖しない)") };
        if (otherJobs is not null)
        {
            foreach (var (id, name) in otherJobs)
            {
                if (id != original?.Id) nextChoices.Add(new NextJobChoice(id, $"{name} ({id})"));
            }
        }
        NextJobOptions = nextChoices;
        _name = original?.Name ?? "";
        _cron = original?.Cron ?? "0 0 * * *";
        _prompt = original?.Prompt ?? "";
        Enabled = original?.Enabled ?? false; // 新しい予約は、確かめてからONにできるよう、OFFで始める
        _selectedAgentId = original?.Agent ?? Participants.GeminiId;
        _selectedLevelId = original?.Level ?? PermissionLevelOption.PartialId;
        _group = original?.Group ?? "";
        _nextJobId = original?.NextJobId ?? "";
        _delayMinutes = Math.Max(0, original?.DelayMinutes ?? 0);
        _requireApproval = original?.RequireApproval ?? false;
        LevelOptions = new ObservableCollection<PermissionLevelOption>();
        ModelChoices = new ObservableCollection<ModelChoice>();
        _selectedModel = null!;
        RefreshLevels();
        RefreshModels(original?.Model, keep: true);
        RefreshPreview();
    }

    /// <summary>窓の見出し。</summary>
    public string Title => _original is null ? "予約を追加" : "予約を編集";

    /// <summary>相手の選択肢(クロ・ジェミ・チャッピー、およびagy経由のクロ・チャッピー)。</summary>
    public IReadOnlyList<AgentChoice> AgentOptions { get; }

    /// <summary>既存グループ名の選択肢。</summary>
    public IReadOnlyList<string> GroupOptions { get; }

    /// <summary>次の予約(連鎖先)の選択肢。</summary>
    public IReadOnlyList<NextJobChoice> NextJobOptions { get; }

    /// <summary>名前(会議室の名前にもなる)。</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (Set(ref _name, value ?? "")) Raise(nameof(ValidationError));
        }
    }

    /// <summary>cron式。</summary>
    public string Cron
    {
        get => _cron;
        set
        {
            if (!Set(ref _cron, value ?? "")) return;
            RefreshPreview();
            Raise(nameof(ValidationError));
        }
    }

    /// <summary>cron式の下に出す説明(読めれば「次の3回」、読めなければ理由)。</summary>
    public string CronPreview
    {
        get => _cronPreview;
        private set => Set(ref _cronPreview, value);
    }

    /// <summary>送る本文。</summary>
    public string Prompt
    {
        get => _prompt;
        set
        {
            if (Set(ref _prompt, value ?? "")) Raise(nameof(ValidationError));
        }
    }

    /// <summary>保存したあと、すぐ動かすか。</summary>
    public bool Enabled { get; set; }

    /// <summary>選ばれている相手の識別名。変えると、段階とモデルの選択肢が、その相手のものに変わる。</summary>
    public string SelectedAgentId
    {
        get => _selectedAgentId;
        set
        {
            if (string.IsNullOrEmpty(value) || !Set(ref _selectedAgentId, value)) return;
            RefreshLevels();
            RefreshModels(null, keep: false);
            Raise(nameof(CanChooseModel));
        }
    }

    /// <summary>選べる段階の一覧(相手によって名前が変わる)。</summary>
    public ObservableCollection<PermissionLevelOption> LevelOptions { get; }

    /// <summary>選ばれている段階(read / partial / full)。</summary>
    public string SelectedLevelId
    {
        get => _selectedLevelId;
        set
        {
            if (!string.IsNullOrEmpty(value)) Set(ref _selectedLevelId, value);
        }
    }

    /// <summary>選べるモデルの一覧(先頭は「ふだんの設定のまま」)。</summary>
    public ObservableCollection<ModelChoice> ModelChoices { get; }

    /// <summary>選ばれているモデル。</summary>
    public ModelChoice SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (value is not null) Set(ref _selectedModel, value);
        }
    }

    /// <summary>グループに所属しているならtrue(個別のcronは無効になる)。</summary>
    public bool IsInGroup => !string.IsNullOrWhiteSpace(_group);

    /// <summary>個別タスクのcron入力欄を有効にするか(未分類のときのみtrue)。</summary>
    public bool IsIndividualCronEnabled => !IsInGroup;

    /// <summary>グループ名(空なら未分類)。</summary>
    public string Group
    {
        get => _group;
        set
        {
            if (!Set(ref _group, value ?? "")) return;
            Raise(nameof(IsInGroup));
            Raise(nameof(IsIndividualCronEnabled));
            RefreshPreview();
            Raise(nameof(ValidationError));
        }
    }

    /// <summary>成功後に続けて動かす次の予約の識別名(空なら連鎖しない)。</summary>
    public string NextJobId
    {
        get => _nextJobId;
        set
        {
            if (Set(ref _nextJobId, value ?? "")) Raise(nameof(ValidationError));
        }
    }

    /// <summary>次の予約を動かすまでの待機分数。</summary>
    public int DelayMinutes
    {
        get => _delayMinutes;
        set => Set(ref _delayMinutes, Math.Max(0, value));
    }

    /// <summary>完了後に人の確認(HITL)を待ってから次へ進むならtrue。</summary>
    public bool RequireApproval
    {
        get => _requireApproval;
        set
        {
            if (Set(ref _requireApproval, value)) Raise(nameof(ValidationError));
        }
    }

    /// <summary>この相手は、モデルを選べるか(チャッピーは固定)。</summary>
    public bool CanChooseModel => _selectedAgentId != Participants.ChappyId;

    /// <summary>入力の誤り(なければ空)。保存ボタンの可否に使う。</summary>
    public string ValidationError
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_name)) return "名前を入れてください。";
            if (!IsInGroup && !string.IsNullOrWhiteSpace(_cron) && !CronExpression.TryParse(_cron, out _, out var error)) return error;
            if (string.IsNullOrWhiteSpace(_prompt)) return "プロンプト(送る本文)を入れてください。";
            return "";
        }
    }

    private ScheduledJob BuildCandidate(string id)
    {
        var model = CanChooseModel ? _selectedModel.Value : null;
        var group = string.IsNullOrWhiteSpace(_group) ? null : _group.Trim();
        var nextJobId = string.IsNullOrWhiteSpace(_nextJobId) ? null : _nextJobId.Trim();
        return new ScheduledJob(id, _name.Trim(), _cron.Trim(),
            _selectedAgentId, _selectedLevelId, _prompt.Trim(), Enabled, model,
            group, nextJobId, _delayMinutes, _requireApproval);
    }

    /// <summary>入力から予約を作る(誤りがあるときは例外)。編集なら識別名を引き継ぎ、新規なら新しく付ける。</summary>
    /// <returns>予約</returns>
    /// <exception cref="InvalidOperationException">入力に誤りがあるとき</exception>
    public ScheduledJob Build()
    {
        var error = ValidationError;
        if (error.Length > 0) throw new InvalidOperationException(error);
        return BuildCandidate(_original?.Id ?? "job-" + Guid.NewGuid().ToString("N")[..8]);
    }

    /// <summary>相手に合わせて、段階の選択肢を作り直す(いまの段階が選べなければ、読むだけに戻す)。</summary>
    private void RefreshLevels()
    {
        LevelOptions.Clear();
        foreach (var o in PermissionLevelOption.For(canFull: true, partialIsEditOnly: _selectedAgentId == Participants.GeminiId || Participants.IsAgyProxy(_selectedAgentId)))
            LevelOptions.Add(o);
        if (LevelOptions.All(o => o.Id != _selectedLevelId)) SelectedLevelId = PermissionLevelOption.ReadId;
        Raise(nameof(SelectedLevelId));
    }

    /// <summary>相手に合わせて、モデルの選択肢を作り直す。</summary>
    /// <param name="value">選んでおくモデルの値(null=ふだんのまま)</param>
    /// <param name="keep">指定の値を選び直すか(相手を変えたときは、ふだんのままに戻す)</param>
    private void RefreshModels(string? value, bool keep)
    {
        ModelChoices.Clear();
        var usual = new ModelChoice(null, "ふだんの設定のまま");
        ModelChoices.Add(usual);
        if (CanChooseModel)
        {
            if (_selectedAgentId == Participants.GeminiId || Participants.IsAgyProxy(_selectedAgentId)) ModelChoices.Add(new ModelChoice("", "指定なし(agyの既定)"));
            foreach (var o in _modelOptionsFor(_selectedAgentId)) ModelChoices.Add(new ModelChoice(o.Id, o.Label));
            // 一覧にないモデル(古い名前など)が書かれていても、消えないよう選択肢に足す
            if (keep && value is { Length: > 0 } && ModelChoices.All(c => c.Value != value))
                ModelChoices.Add(new ModelChoice(value, value + "(一覧にありません)"));
        }
        _selectedModel = (keep ? ModelChoices.FirstOrDefault(c => c.Value == value) : null) ?? usual;
        Raise(nameof(SelectedModel));
    }

    /// <summary>cron式の下の説明を作り直す。</summary>
    private void RefreshPreview()
    {
        if (IsInGroup)
        {
            CronPreview = "※ グループに所属しているため無効です(グループ設定はループ設定画面で管理します)";
            return;
        }
        if (string.IsNullOrWhiteSpace(_cron))
        {
            CronPreview = "(cronなし: 連鎖または手動で実行します)";
            return;
        }
        if (!CronExpression.TryParse(_cron, out var expr, out var error))
        {
            CronPreview = "⚠ " + error;
            return;
        }
        var times = new List<string>();
        var t = _clock();
        for (var i = 0; i < PreviewCount; i++)
        {
            var next = expr!.Next(t);
            if (next is null) break;
            times.Add(next.Value.ToString("M/d(ddd) HH:mm"));
            t = next.Value;
        }
        CronPreview = times.Count == 0 ? "(次の予定はありません)" : "次の" + times.Count + "回: " + string.Join(" / ", times);
    }
}
