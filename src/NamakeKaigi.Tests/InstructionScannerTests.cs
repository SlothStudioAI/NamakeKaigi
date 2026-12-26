using System.IO;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.ViewModels;
using Xunit;

namespace NamakeKaigi.Tests;

/// <summary>指示書スキャン・プロンプト合成・工程編集ViewModelのテスト。</summary>
public class InstructionScannerTests : IDisposable
{
    private readonly string _tempDir;

    public InstructionScannerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NamakeKaigi_InstTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void Scan_フォルダが存在しない場合は空リストを返す()
    {
        Assert.Empty(InstructionScanner.Scan(_tempDir));
        Assert.Empty(InstructionScanner.Scan(null));
    }

    [Fact]
    public void Scan_namake配下とinstructions配下のmdを列挙できる()
    {
        var namakeDir = Path.Combine(_tempDir, ".namake", "instructions");
        var plainDir = Path.Combine(_tempDir, "instructions");
        Directory.CreateDirectory(namakeDir);
        Directory.CreateDirectory(plainDir);
        File.WriteAllText(Path.Combine(namakeDir, "review.md"), "# レビュー");
        File.WriteAllText(Path.Combine(plainDir, "design.md"), "# 設計");
        File.WriteAllText(Path.Combine(namakeDir, "memo.txt"), "無視される");

        var list = InstructionScanner.Scan(_tempDir);
        Assert.Equal(2, list.Count);
        Assert.Contains(list, i => i.Name == "review" && i.RelativePath == ".namake/instructions/review.md");
        Assert.Contains(list, i => i.Name == "design" && i.RelativePath == "instructions/design.md");
    }

    [Fact]
    public void ComposePrompt_両方未指定なら元のPromptをそのまま返す()
    {
        var job = new ScheduledJob("j1", "通常", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "元の指示", true);
        var result = InstructionScanner.ComposePrompt(job, _tempDir, Array.Empty<RosterMember>());
        Assert.Equal("元の指示", result);
    }

    [Fact]
    public void ComposePrompt_サブエージェントと指示書と補足指示を合成できる()
    {
        var namakeDir = Path.Combine(_tempDir, ".namake", "instructions");
        Directory.CreateDirectory(namakeDir);
        File.WriteAllText(Path.Combine(namakeDir, "review.md"), "境界値と例外処理を確認する。");

        var roster = new[]
        {
            new RosterMember("claude", "共通", "careful-eye", "慎重な目 (サイサ)", "細かい違和感に気づく性格", null, "推測で断定せず実コードを確認する。", "dummy.md"),
        };
        var job = new ScheduledJob(
            "j1", "コードレビュー", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "差分を確認して。", true,
            SubAgentName: "careful-eye",
            InstructionPath: ".namake/instructions/review.md");

        var result = InstructionScanner.ComposePrompt(job, _tempDir, roster);
        Assert.Contains("[サブエージェント性格・行動ルール: 慎重な目 (サイサ)]", result);
        Assert.Contains("細かい違和感に気づく性格", result);
        Assert.Contains("推測で断定せず実コードを確認する。", result);
        Assert.Contains("[指示書: review.md]", result);
        Assert.Contains("境界値と例外処理を確認する。", result);
        Assert.Contains("[工程の指示]\n差分を確認して。", result);
    }

    [Fact]
    public void StepEditViewModel_新規作成でサブエージェントや指示書があれば補足空でも保存できる()
    {
        var roster = new[]
        {
            new RosterMember("claude", "共通", "careful", "慎重派", "丁寧に見る", null, "ルール", "a.md"),
        };
        var insts = new[]
        {
            new InstructionFile("review", ".namake/instructions/review.md", "full.md"),
        };

        var vm = new StepEditViewModel(null, "開発ループ", _ => Array.Empty<ModelOption>(), null, roster, insts);
        Assert.False(vm.CanSave);

        vm.Name = "レビュー工程";
        Assert.False(vm.CanSave);

        vm.SelectedSubAgent = vm.SubAgentOptions.First(s => s.Name == "careful");
        vm.SelectedInstruction = vm.InstructionOptions.First(i => i.Path == ".namake/instructions/review.md");
        Assert.True(vm.CanSave);

        var built = vm.Build();
        Assert.Equal("レビュー工程", built.Name);
        Assert.Equal("開発ループ", built.Group);
        Assert.Equal("", built.Cron);
        Assert.Equal("careful", built.SubAgentName);
        Assert.Equal(".namake/instructions/review.md", built.InstructionPath);
    }

    [Fact]
    public void StepEditViewModel_定番指示書プリセットを選ぶと工程名と推奨権限が自動で入る()
    {
        var vm = new StepEditViewModel(null, "開発ループ", _ => Array.Empty<ModelOption>());

        var reviewInst = vm.InstructionOptions.First(i => i.Path == "preset:review");
        vm.SelectedInstruction = reviewInst;
        Assert.Equal("コードレビュー", vm.Name);
        Assert.Equal(PermissionLevelOption.ReadId, vm.SelectedLevelId);
        Assert.True(vm.RequireApproval);

        // 別のプリセットへ切り替えれば工程名・推奨権限も切り替わる
        var testInst = vm.InstructionOptions.First(i => i.Path == "preset:test");
        vm.SelectedInstruction = testInst;
        Assert.Equal("テスト・動作確認", vm.Name);
        Assert.Equal(PermissionLevelOption.FullId, vm.SelectedLevelId);
    }

    [Fact]
    public void ComposePrompt_性格と指示書がプリセットIDでも合成できる()
    {
        var job = new ScheduledJob(
            "j1", "レビュー", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "対象は src/ です。", true,
            SubAgentName: "preset:careful",
            InstructionPath: "preset:review");

        var result = InstructionScanner.ComposePrompt(job, _tempDir, Array.Empty<RosterMember>());
        Assert.Contains("細かい違和感に気づく慎重派", result);
        Assert.Contains("[指示書: コードレビュー]", result);
        Assert.Contains("[工程の指示]\n対象は src/ です。", result);
    }

    [Fact]
    public void StepEditWindow_ControlStylesを読み込んで例外なく生成できる()
    {
        UiThread.Run(() =>
        {
            var vm = new StepEditViewModel(null, "開発ループ", _ => Array.Empty<ModelOption>());
            var win = new NamakeKaigi.Views.StepEditWindow(vm);
            Assert.NotNull(win);
            win.Close();
        });
    }
}
