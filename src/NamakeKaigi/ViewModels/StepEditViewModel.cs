using System.Collections.ObjectModel;
using NamakeKaigi.Models;
using NamakeKaigi.Services;

namespace NamakeKaigi.ViewModels;

/// <summary>工程編集窓の「サブエージェント(性格)」の選択肢1つ。</summary>
/// <param name="Name">名簿上の識別名(nullなら指定なし)</param>
/// <param name="Label">画面に出す名前</param>
/// <param name="Description">性格・役割の説明(プレビュー表示用)</param>
public sealed record SubAgentChoice(string? Name, string Label, string Description);

/// <summary>工程編集窓の「指示書(.md)」の選択肢1つ。</summary>
/// <param name="Path">作業フォルダからの相対パス(nullなら指定なし)</param>
/// <param name="Label">画面に出す名前</param>
public sealed record InstructionChoice(string? Path, string Label);

/// <summary>
/// ループ設定から直接「工程」を新規作成・編集するダイアログの ViewModel。
/// 工程名・AI・権限・サブエージェント(性格)・指示書(.md)・補足指示・待機分数・HITLを編集する。
/// </summary>
public sealed class StepEditViewModel : ViewModelBase
{
    private readonly ScheduledJob? _original;
    private readonly string _groupName;
    private readonly Func<string, IReadOnlyList<ModelOption>> _modelOptionsFor;
    private string _name;
    private string _autoFilledName = "";
    private string _prompt;
    private string _selectedAgentId;
    private string _selectedLevelId;
    private ModelChoice _selectedModel;
    private SubAgentChoice _selectedSubAgent;
    private InstructionChoice _selectedInstruction;
    private int _delayMinutes;
    private bool _requireApproval;

    /// <summary>工程編集の状態を作る。</summary>
    /// <param name="original">編集対象の工程(新規作成ならnull)</param>
    /// <param name="groupName">所属するグループ名</param>
    /// <param name="modelOptionsFor">AI識別名からモデル一覧を返す関数</param>
    /// <param name="resolveAgentName">AI識別名から表示名を返す関数</param>
    /// <param name="roster">名簿メンバー一覧</param>
    /// <param name="instructions">指示書ファイル一覧</param>
    public StepEditViewModel(
        ScheduledJob? original,
        string groupName,
        Func<string, IReadOnlyList<ModelOption>> modelOptionsFor,
        Func<string, string>? resolveAgentName = null,
        IReadOnlyList<RosterMember>? roster = null,
        IReadOnlyList<InstructionFile>? instructions = null)
    {
        _original = original;
        _groupName = groupName;
        _modelOptionsFor = modelOptionsFor;
        var resolve = resolveAgentName ?? (id => Participants.Get(id).DisplayName);

        AgentOptions = Participants.StandardAis.Append(Participants.AgyClaude)
            .Select(p => new AgentChoice(p.Id, resolve(p.Id)))
            .ToList();

        var subAgents = new List<SubAgentChoice> { new(null, "（指定なし）", "") };
        foreach (var p in StepPresets.Personalities)
            subAgents.Add(new SubAgentChoice(p.Id, p.Label, p.Description));
        if (roster is not null)
        {
            foreach (var m in roster.DistinctBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                var label = string.Equals(m.DisplayName, m.Name, StringComparison.OrdinalIgnoreCase)
                    ? $"{m.Name} [{m.Team}]"
                    : $"{m.DisplayName} ({m.Name}) [{m.Team}]";
                subAgents.Add(new SubAgentChoice(m.Name, label, m.Description));
            }
        }
        SubAgentOptions = subAgents;

        var instList = new List<InstructionChoice> { new(null, "（指定なし）") };
        foreach (var ip in StepPresets.Instructions)
            instList.Add(new InstructionChoice(ip.Id, ip.Label));
        if (instructions is not null)
        {
            foreach (var f in instructions)
                instList.Add(new InstructionChoice(f.RelativePath, $"{f.Name} ({f.RelativePath})"));
        }
        if (!string.IsNullOrWhiteSpace(original?.InstructionPath) &&
            instList.All(x => !string.Equals(x.Path, original.InstructionPath, StringComparison.OrdinalIgnoreCase)))
        {
            instList.Add(new InstructionChoice(original.InstructionPath, $"{original.InstructionPath} (見つかりません)"));
        }
        InstructionOptions = instList;

        _name = original?.Name ?? "";
        _prompt = original?.Prompt ?? "";
        _selectedAgentId = original?.Agent ?? Participants.ClaudeId;
        _selectedLevelId = original?.Level ?? PermissionLevelOption.PartialId;
        _delayMinutes = original?.DelayMinutes ?? 0;
        _requireApproval = original?.RequireApproval ?? false;

        _selectedSubAgent = SubAgentOptions.FirstOrDefault(s =>
            string.Equals(s.Name, original?.SubAgentName, StringComparison.OrdinalIgnoreCase))
            ?? SubAgentOptions[0];
        if (!string.IsNullOrWhiteSpace(original?.SubAgentName) && _selectedSubAgent.Name is null)
        {
            var missing = new SubAgentChoice(original.SubAgentName, $"{original.SubAgentName} (名簿に見つかりません)", "");
            subAgents.Add(missing);
            _selectedSubAgent = missing;
        }

        _selectedInstruction = InstructionOptions.FirstOrDefault(i =>
            string.Equals(i.Path, original?.InstructionPath, StringComparison.OrdinalIgnoreCase))
            ?? InstructionOptions[0];

        _selectedModel = new ModelChoice(null, "ふだんの設定のまま");
        RefreshLevels();
        RebuildModelOptions(original?.Model);
    }

    /// <summary>新規作成モードならtrue。</summary>
    public bool IsNew => _original is null;

    /// <summary>画面のタイトル。</summary>
    public string WindowTitle => IsNew ? "新しい工程を追加" : "工程を編集";

    /// <summary>選べるAIの一覧。</summary>
    public IReadOnlyList<AgentChoice> AgentOptions { get; }

    /// <summary>選べる権限の一覧。</summary>
    public ObservableCollection<PermissionLevelOption> LevelOptions { get; } = new();

    /// <summary>選べるモデルの一覧。</summary>
    public ObservableCollection<ModelChoice> ModelOptions { get; } = new();

    /// <summary>選べるサブエージェント(性格)の一覧。</summary>
    public IReadOnlyList<SubAgentChoice> SubAgentOptions { get; }

    /// <summary>選べる指示書(.md)の一覧。</summary>
    public IReadOnlyList<InstructionChoice> InstructionOptions { get; }

    /// <summary>工程名。</summary>
    public string Name
    {
        get => _name;
        set { if (Set(ref _name, value)) Raise(nameof(CanSave)); }
    }

    /// <summary>選んだAIの識別名。</summary>
    public string SelectedAgentId
    {
        get => _selectedAgentId;
        set
        {
            if (!Set(ref _selectedAgentId, value)) return;
            RefreshLevels();
            RebuildModelOptions(null);
            Raise(nameof(CanSave));
        }
    }

    /// <summary>選んだ権限の識別名。</summary>
    public string SelectedLevelId
    {
        get => _selectedLevelId;
        set
        {
            if (!Set(ref _selectedLevelId, value)) return;
            Raise(nameof(LevelHintText));
        }
    }

    /// <summary>選んだ権限に応じた1行の目安。</summary>
    public string LevelHintText => _selectedLevelId switch
    {
        PermissionLevelOption.ReadId => "目安: 調査・設計確認・コードレビュー向き（ファイルを書き換えません）",
        PermissionLevelOption.FullId => "目安: テスト・ビルド実行向き（コマンド実行も許可されます）",
        _ => "目安: 実装・コード修正向き（ファイルの作成・編集ができます）",
    };

    /// <summary>選んだモデル。</summary>
    public ModelChoice SelectedModel
    {
        get => _selectedModel;
        set => Set(ref _selectedModel, value);
    }

    /// <summary>選んだサブエージェント(性格)。</summary>
    public SubAgentChoice SelectedSubAgent
    {
        get => _selectedSubAgent;
        set
        {
            if (!Set(ref _selectedSubAgent, value)) return;
            Raise(nameof(SubAgentDescription));
            Raise(nameof(CanSave));
        }
    }

    /// <summary>選択中サブエージェントの説明。</summary>
    public string SubAgentDescription => _selectedSubAgent.Description;

    /// <summary>選んだ指示書(.md)。</summary>
    public InstructionChoice SelectedInstruction
    {
        get => _selectedInstruction;
        set
        {
            if (!Set(ref _selectedInstruction, value)) return;
            ApplyInstructionPresetDefaults(value.Path);
            Raise(nameof(CanSave));
        }
    }

    private void ApplyInstructionPresetDefaults(string? path)
    {
        var preset = StepPresets.FindInstruction(path);
        if (preset is null) return;

        if (string.IsNullOrWhiteSpace(_name) || _name == _autoFilledName)
        {
            _autoFilledName = preset.DefaultStepName;
            Name = preset.DefaultStepName;
        }
        if (LevelOptions.Any(o => o.Id == preset.RecommendedLevelId))
            SelectedLevelId = preset.RecommendedLevelId;
        if (IsNew)
            RequireApproval = preset.RecommendedApproval;
    }

    /// <summary>工程の補足指示(Prompt)。</summary>
    public string Prompt
    {
        get => _prompt;
        set { if (Set(ref _prompt, value)) Raise(nameof(CanSave)); }
    }

    /// <summary>次工程までの待機分数。</summary>
    public int DelayMinutes
    {
        get => _delayMinutes;
        set => Set(ref _delayMinutes, Math.Max(0, value));
    }

    /// <summary>完了後に人の確認(HITL)を待つならtrue。</summary>
    public bool RequireApproval
    {
        get => _requireApproval;
        set => Set(ref _requireApproval, value);
    }

    /// <summary>入力内容が保存可能ならtrue(工程名があり、かつ補足指示・サブエージェント・指示書のいずれかがある)。</summary>
    public bool CanSave =>
        !string.IsNullOrWhiteSpace(_name) &&
        (!string.IsNullOrWhiteSpace(_prompt) ||
         !string.IsNullOrWhiteSpace(_selectedSubAgent.Name) ||
         !string.IsNullOrWhiteSpace(_selectedInstruction.Path));

    /// <summary>入力内容から ScheduledJob を組み立てて返す。</summary>
    /// <returns>保存する予約/工程データ</returns>
    public ScheduledJob Build()
    {
        var name = _name.Trim();
        var prompt = _prompt.Trim();
        var subAgent = string.IsNullOrWhiteSpace(_selectedSubAgent.Name) ? null : _selectedSubAgent.Name;
        var instruction = string.IsNullOrWhiteSpace(_selectedInstruction.Path) ? null : _selectedInstruction.Path;
        var delay = Math.Max(0, _delayMinutes);

        if (_original is not null)
        {
            return _original with
            {
                Name = name,
                Agent = _selectedAgentId,
                Level = _selectedLevelId,
                Model = _selectedModel.Value,
                Prompt = prompt,
                DelayMinutes = delay,
                RequireApproval = _requireApproval,
                SubAgentName = subAgent,
                InstructionPath = instruction,
            };
        }

        var id = $"step_{Guid.NewGuid().ToString("N")[..8]}";
        return new ScheduledJob(
            Id: id,
            Name: name,
            Cron: "",
            Agent: _selectedAgentId,
            Level: _selectedLevelId,
            Prompt: prompt,
            Enabled: false,
            Model: _selectedModel.Value,
            Group: _groupName,
            DelayMinutes: delay,
            RequireApproval: _requireApproval,
            SubAgentName: subAgent,
            InstructionPath: instruction);
    }

    private void RefreshLevels()
    {
        LevelOptions.Clear();
        var partialIsEditOnly = _selectedAgentId == Participants.GeminiId || Participants.IsAgyProxy(_selectedAgentId);
        foreach (var o in PermissionLevelOption.For(canFull: true, partialIsEditOnly: partialIsEditOnly))
            LevelOptions.Add(o);
        if (LevelOptions.All(o => o.Id != _selectedLevelId))
        {
            _selectedLevelId = PermissionLevelOption.ReadId;
            Raise(nameof(SelectedLevelId));
        }
    }

    private void RebuildModelOptions(string? current)
    {
        ModelOptions.Clear();
        ModelOptions.Add(new ModelChoice(null, "ふだんの設定のまま"));
        ModelOptions.Add(new ModelChoice("", "指定なし (CLIの既定)"));
        foreach (var opt in _modelOptionsFor(_selectedAgentId))
        {
            if (string.IsNullOrWhiteSpace(opt.Id)) continue;
            ModelOptions.Add(new ModelChoice(opt.Id, opt.Label));
        }
        if (current is { Length: > 0 } && ModelOptions.All(m => m.Value != current))
        {
            ModelOptions.Add(new ModelChoice(current, current + "(一覧にありません)"));
        }
        SelectedModel = ModelOptions.FirstOrDefault(m => m.Value == current) ?? ModelOptions[0];
    }
}
