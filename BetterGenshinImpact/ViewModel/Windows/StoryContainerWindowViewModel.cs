using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.GameTask.SoloTask.Execution;
using BetterGenshinImpact.GameTask.StoryContainer;
using BetterGenshinImpact.Service;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterGenshinImpact.ViewModel.Windows;

/// <summary>章节/幕分组（按主线章节或任务名归类）。</summary>
public partial class StoryChapterItem : ObservableObject
{
    public string Title { get; init; } = "";
    public string Subtitle { get; set; } = "";
    public int SortKey { get; init; }
    public ObservableCollection<StoryScriptItem> Scripts { get; } = [];
    [ObservableProperty] private bool _isExpanded;
}

/// <summary>章节下的一个脚本：安柏主线幕（aqXXXX-N）或主仓库跑图脚本（main-XXXX）。</summary>
public partial class StoryScriptItem : ObservableObject
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Desc { get; init; } = "";
    public string Badge { get; init; } = "";
    public bool IsAmber { get; init; }
    public string ChapterTitle { get; init; } = "";
    public ObservableCollection<StoryStepItem> Steps { get; } = [];
    public string Meta => $"{Steps.Count} 节点" + (IsAmber ? " · 含对话/小游戏" : "");
    [ObservableProperty] private bool _isExpanded;
}

/// <summary>脚本里的一个执行节点（步骤）：可单独点 ▶ 执行。</summary>
public partial class StoryStepItem : ObservableObject
{
    public required StoryScriptItem Script { get; init; }
    public int Index { get; init; }
    public string Label { get; init; } = "";
    public string TypeLabel { get; init; } = "";
    public bool IsManual { get; init; }
    public string Detail { get; init; } = "";
    [ObservableProperty] private string _status = "";
}

/// <summary>
/// 「剧情容器」独立窗口：左侧 章/幕 → 脚本 → 节点 树，点任意脚本或步骤即可上号执行；
/// 遇到战斗/解谜/收集等小游戏节点暂停，玩家手动完成后点「我已完成，继续」从下一步接着跑。
/// </summary>
public partial class StoryContainerWindowViewModel : ObservableObject
{
    private static readonly Regex LeadingNumberRegex = new(@"^\[\d+\]\s*", RegexOptions.Compiled);

    private readonly AllConfig _allConfig;
    private readonly TaskStopService _stopService;
    private bool _loadingOptions;
    private CancellationTokenSource? _cts;

    public ObservableCollection<StoryChapterItem> Chapters { get; } = [];
    public string[] MoveModes { get; } = ["run", "walk", "dash"];

    [ObservableProperty] private string _statusHeadline = "就绪";
    [ObservableProperty] private string _statusDetail = "在左侧展开章/幕，点脚本或步骤旁的 ▶ 上号执行；遇到小游戏会暂停等你完成。";
    [ObservableProperty] private string _logText = "";
    [ObservableProperty] private string _treeSummary = "";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isWaitingManual;
    [ObservableProperty] private string _manualPrompt = "";

    [ObservableProperty] private string _moveMode = "run";
    [ObservableProperty] private bool _allowTeleport = true;
    [ObservableProperty] private bool _allowSwim;
    [ObservableProperty] private bool _allowFly;
    [ObservableProperty] private bool _allowClimb;
    [ObservableProperty] private bool _actRunMove = true;
    [ObservableProperty] private bool _followQuestMarker = true;
    [ObservableProperty] private bool _dryRun;
    [ObservableProperty] private bool _strictArrive = true;

    public StoryContainerWindowViewModel(AllConfig allConfig, TaskStopService stopService)
    {
        _allConfig = allConfig;
        _stopService = stopService;
        LoadOptions();
        StoryContainerEngine.LogEmitted += OnEngineLog;
        BuildTree();
    }

    public void Detach()
    {
        StoryContainerEngine.LogEmitted -= OnEngineLog;
    }

    private void OnEngineLog(string line)
    {
        var app = Application.Current;
        if (app is null) return;
        app.Dispatcher.BeginInvoke(() => AppendLog(line));
    }

    private void AppendLog(string line)
    {
        var sb = new StringBuilder(LogText.Length + line.Length + 2);
        sb.Append(LogText);
        if (sb.Length > 0) sb.Append('\n');
        sb.Append(line);
        var text = sb.ToString();
        if (text.Length > 60000) text = text[^60000..];
        LogText = text;
    }

    // ───────── 选项 ─────────
    private void LoadOptions()
    {
        _loadingOptions = true;
        try
        {
            var cfg = StoryContainerConfig.Load();
            MoveMode = string.IsNullOrWhiteSpace(cfg.MoveMode) ? "run" : cfg.MoveMode;
            AllowTeleport = cfg.AllowTeleport;
            AllowSwim = cfg.AllowSwim;
            AllowFly = cfg.AllowFly;
            AllowClimb = cfg.AllowClimb;
            ActRunMove = cfg.ActRunMove;
            FollowQuestMarker = cfg.FollowQuestMarker;
            DryRun = cfg.DryRun;
            StrictArrive = cfg.StrictArrive;
        }
        finally
        {
            _loadingOptions = false;
        }
    }

    private void SaveOptions()
    {
        if (_loadingOptions) return;
        var cfg = StoryContainerConfig.Load();
        cfg.MoveMode = string.IsNullOrWhiteSpace(MoveMode) ? "run" : MoveMode;
        cfg.AllowTeleport = AllowTeleport;
        cfg.AllowSwim = AllowSwim;
        cfg.AllowFly = AllowFly;
        cfg.AllowClimb = AllowClimb;
        cfg.ActRunMove = ActRunMove;
        cfg.FollowQuestMarker = FollowQuestMarker;
        cfg.DryRun = DryRun;
        cfg.StrictArrive = StrictArrive;
        cfg.Save();
    }

    partial void OnMoveModeChanged(string value) => SaveOptions();
    partial void OnAllowTeleportChanged(bool value) => SaveOptions();
    partial void OnAllowSwimChanged(bool value) => SaveOptions();
    partial void OnAllowFlyChanged(bool value) => SaveOptions();
    partial void OnAllowClimbChanged(bool value) => SaveOptions();
    partial void OnActRunMoveChanged(bool value) => SaveOptions();
    partial void OnFollowQuestMarkerChanged(bool value) => SaveOptions();
    partial void OnDryRunChanged(bool value) => SaveOptions();
    partial void OnStrictArriveChanged(bool value) => SaveOptions();

    // ───────── 构建 章 → 脚本 → 步骤 树 ─────────
    [RelayCommand]
    private void Refresh()
    {
        BuildTree();
        StatusDetail = $"已刷新：{TreeSummary}";
    }

    private void BuildTree()
    {
        Chapters.Clear();
        var index = StoryContainerCatalog.ReadIndex();
        var acts = StoryContainerCatalog.ListActs();

        // 主仓库脚本按 desc 首个「 · 」前的章节/幕标题分组
        var mainByHeader = new Dictionary<string, List<StoryIndexEntry>>(StringComparer.Ordinal);
        foreach (var e in index.Values)
        {
            var file = (e.File ?? "").Replace('\\', '/');
            if (!file.StartsWith("main/", StringComparison.OrdinalIgnoreCase)) continue;
            var header = MainHeader(e.Desc);
            if (!mainByHeader.TryGetValue(header, out var list))
                mainByHeader[header] = list = [];
            list.Add(e);
        }

        // 主仓库幕标题的「·」后缀 → 标题，用来和安柏任务名合并成同一章
        var tailToHeader = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var header in mainByHeader.Keys)
        {
            var tail = ActTailOf(header);
            if (!string.IsNullOrEmpty(tail)) tailToHeader[tail] = header;
        }

        var chapterMap = new Dictionary<string, StoryChapterItem>(StringComparer.Ordinal);
        var headerToChapter = new Dictionary<string, StoryChapterItem>(StringComparer.Ordinal);

        StoryChapterItem GetOrAdd(string key, string title, int sortKey, string subtitle = "")
        {
            if (chapterMap.TryGetValue(key, out var c)) return c;
            c = new StoryChapterItem { Title = title, Subtitle = subtitle, SortKey = sortKey };
            chapterMap[key] = c;
            return c;
        }

        // 1) 安柏主线幕：按任务名（quest）分章，尽量合并到同名主仓库章节
        var amberByQuest = acts
            .Where(a => !string.IsNullOrWhiteSpace(a.Quest))
            .GroupBy(a => a.Quest!, StringComparer.Ordinal)
            .Select(g => (Quest: g.Key, QuestId: g.Min(a => a.QuestId), Acts: g.OrderBy(a => a.Act).ThenBy(a => a.Id).ToList()))
            .OrderBy(g => g.QuestId);

        foreach (var q in amberByQuest)
        {
            var matchedHeader = tailToHeader.TryGetValue(q.Quest, out var h) ? h : null;
            string chapterKey, chapterTitle;
            if (matchedHeader is not null)
            {
                chapterKey = "main:" + matchedHeader;
                chapterTitle = matchedHeader;
            }
            else
            {
                var country = CountryOf(q.QuestId);
                chapterKey = "amber:" + q.Quest;
                chapterTitle = string.IsNullOrEmpty(country) ? q.Quest : $"{country} · {q.Quest}";
            }

            var chapter = GetOrAdd(chapterKey, chapterTitle, 100000 + q.QuestId);
            if (matchedHeader is not null) headerToChapter[matchedHeader] = chapter;

            foreach (var act in q.Acts)
            {
                var file = ActFile.Load("story/amber/" + act.Id + ".json", act.Id);
                if (file is null || file.Steps.Count == 0) continue;
                var script = new StoryScriptItem
                {
                    Id = act.Id,
                    Title = string.IsNullOrWhiteSpace(file.Name) ? act.Name : file.Name!,
                    Desc = $"安柏主线 · {act.Quest} · {act.Summary}",
                    Badge = "安柏主线",
                    IsAmber = true,
                    ChapterTitle = chapter.Title
                };
                AddSteps(script, file.Steps);
                chapter.Scripts.Add(script);
            }
        }

        // 2) 主仓库脚本：挂到已合并的章节，或单独按章节/幕标题成章
        foreach (var (header, entries) in mainByHeader.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!headerToChapter.TryGetValue(header, out var chapter))
            {
                chapter = GetOrAdd("main:" + header, header, 200000 + MainChapterOrder(header));
                headerToChapter[header] = chapter;
            }

            foreach (var e in entries.OrderBy(x => MainVariantRank(x.Id)).ThenBy(x => x.Id, StringComparer.Ordinal))
            {
                var doc = StoryDocument.Load("story/" + e.File);
                if (doc is null || doc.Steps.Count == 0) continue;
                var script = new StoryScriptItem
                {
                    Id = e.Id,
                    Title = string.IsNullOrWhiteSpace(doc.Name) ? e.Name : doc.Name!,
                    Desc = string.IsNullOrWhiteSpace(e.Desc) ? doc.Desc ?? "" : e.Desc,
                    Badge = BadgeOfMain(e.Id),
                    IsAmber = false,
                    ChapterTitle = chapter.Title
                };
                AddSteps(script, doc.Steps);
                chapter.Scripts.Add(script);
            }
        }

        foreach (var chapter in chapterMap.Values.OrderBy(c => c.SortKey).ThenBy(c => c.Title, StringComparer.Ordinal))
        {
            if (chapter.Scripts.Count == 0) continue;
            chapter.Subtitle = $"{chapter.Scripts.Count} 个脚本";
            Chapters.Add(chapter);
        }

        if (Chapters.Count > 0)
        {
            var first = Chapters.FirstOrDefault(c => c.Title.Contains("空月之歌") || c.Scripts.Count > 0) ?? Chapters[0];
            first.IsExpanded = true;
            if (first.Scripts.Count > 0) first.Scripts[0].IsExpanded = true;
        }

        var totalScripts = Chapters.Sum(c => c.Scripts.Count);
        var totalSteps = Chapters.Sum(c => c.Scripts.Sum(s => s.Steps.Count));
        TreeSummary = $"共 {Chapters.Count} 章 · {totalScripts} 个脚本 · {totalSteps} 个节点";
    }

    private static void AddSteps(StoryScriptItem script, List<StoryStep> steps)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            var comment = StoryStepClassifier.CommentOf(s);
            if (StoryStepClassifier.ClassOf(s) == "route")
                comment = LeadingNumberRegex.Replace(comment, "");
            var detail = !string.IsNullOrWhiteSpace(s.SkipReason) ? s.SkipReason! : "";
            script.Steps.Add(new StoryStepItem
            {
                Script = script,
                Index = i,
                Label = $"{i + 1}. {comment}",
                TypeLabel = StoryStepClassifier.TypeLabel(s),
                IsManual = StoryStepClassifier.IsAlwaysManual(s),
                Detail = detail
            });
        }
    }

    private static string MainHeader(string? desc)
    {
        var d = (desc ?? "").Trim();
        var i = d.IndexOf(" · ", StringComparison.Ordinal);
        return i > 0 ? d[..i].Trim() : d;
    }

    private static string ActTailOf(string header)
    {
        var i = header.LastIndexOfAny(['·', '・']);
        return i >= 0 ? header[(i + 1)..].Trim() : header.Trim();
    }

    private static string BadgeOfMain(string id)
    {
        if (id.StartsWith("raw-", StringComparison.OrdinalIgnoreCase)) return "主仓库·原版";
        if (id.StartsWith("opt-", StringComparison.OrdinalIgnoreCase)) return "主仓库·优化";
        if (id.Contains("all-flow", StringComparison.OrdinalIgnoreCase)) return "主仓库·全流程";
        return "主仓库";
    }

    private static int MainVariantRank(string id)
    {
        if (id.StartsWith("raw-", StringComparison.OrdinalIgnoreCase)) return 2;
        if (id.StartsWith("opt-", StringComparison.OrdinalIgnoreCase)) return 3;
        return 1;
    }

    private static string CountryOf(int questId)
    {
        return (questId / 100) switch
        {
            10 => "蒙德",
            11 => "璃月",
            12 => "稻妻",
            13 => "须弥",
            14 => "枫丹",
            15 => "纳塔",
            16 => "挪德卡莱",
            17 => "至冬",
            _ => ""
        };
    }

    private static int MainChapterOrder(string header)
    {
        if (header.Contains("空月之歌"))
        {
            var act = header.Contains("序奏") ? 0 : ParseActNumber(header);
            return 1600 + act * 10;
        }
        var m = Regex.Match(header, @"第([一二三四五六七八九十]+)章");
        var chapterNo = m.Success ? ParseChineseNumber(m.Groups[1].Value) : 0;
        return chapterNo * 100 + ParseActNumber(header) * 10;
    }

    private static int ParseActNumber(string header)
    {
        var m = Regex.Match(header, @"第([一二三四五六七八九十]+)幕");
        return m.Success ? ParseChineseNumber(m.Groups[1].Value) : 0;
    }

    private static int ParseChineseNumber(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        if (s == "十") return 10;
        var ten = s.IndexOf('十');
        if (ten < 0) return s.Length == 1 && s[0] is >= '一' and <= '九' ? s[0] - '一' + 1 : 0;
        var tens = ten == 0 ? 1 : s[0] - '一' + 1;
        var ones = ten == s.Length - 1 ? 0 : s[^1] - '一' + 1;
        return tens * 10 + ones;
    }

    private StoryScriptItem? FindScript(string id)
        => Chapters.SelectMany(c => c.Scripts).FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    private StoryChapterItem? FindChapter(StoryScriptItem script)
        => Chapters.FirstOrDefault(c => c.Scripts.Contains(script));

    // ───────── 执行 ─────────
    [RelayCommand]
    private async Task RunScriptAsync(StoryScriptItem? script)
    {
        if (script is null || script.Steps.Count == 0) return;
        if (IsRunning) { StatusDetail = "已有节点在执行，等这次结束或先点「停止」"; return; }
        script.IsExpanded = true;
        var chapter = FindChapter(script);
        if (chapter is not null) chapter.IsExpanded = true;
        await RunRangeAsync(script, 0, script.Steps.Count - 1);
    }

    [RelayCommand]
    private async Task RunStepAsync(StoryStepItem? step)
    {
        if (step is null) return;
        if (IsRunning) { StatusDetail = "已有节点在执行，等这次结束或先点「停止」"; return; }
        step.Script.IsExpanded = true;
        var chapter = FindChapter(step.Script);
        if (chapter is not null) chapter.IsExpanded = true;
        await RunRangeAsync(step.Script, step.Index, step.Index);
    }

    [RelayCommand]
    private async Task ContinueManualAsync()
    {
        if (IsRunning || !IsWaitingManual) return;
        var np = StoryNodeProgress.Load();
        var script = string.IsNullOrWhiteSpace(np.Story) ? null : FindScript(np.Story!);
        if (script is null)
        {
            IsWaitingManual = false;
            StatusHeadline = "就绪";
            StatusDetail = "没有找到刚才挂起的脚本，请重新点节点执行";
            return;
        }

        var waitIndex = np.NextStep - 1;
        if (waitIndex >= 0 && waitIndex < script.Steps.Count)
            script.Steps[waitIndex].Status = "✓ 已完成";

        IsWaitingManual = false;
        ManualPrompt = "";
        if (np.NextStep > np.EndStep)
        {
            StoryNodeProgress.Clear();
            StatusHeadline = "手动节点已完成";
            StatusDetail = "这一次选中的节点已全部完成（可在左侧继续点下一个节点）";
            return;
        }

        await RunRangeAsync(script, np.NextStep, np.EndStep);
    }

    [RelayCommand]
    private void Stop()
    {
        if (!IsRunning) return;
        StatusDetail = "正在停止…";
        _cts?.Cancel();
        _stopService.StopAll(TaskStopReason.UserRequested);
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(StoryContainerPaths.UserRoot);
            Process.Start("explorer.exe", StoryContainerPaths.UserRoot.Replace('/', '\\'));
        }
        catch (Exception e)
        {
            StatusDetail = "打开目录失败：" + e.Message;
        }
    }

    private async Task RunRangeAsync(StoryScriptItem script, int start, int end)
    {
        if (IsRunning) return;
        start = Math.Max(0, start);
        end = Math.Min(end, script.Steps.Count - 1);
        if (start > end)
        {
            StatusHeadline = "完成";
            StatusDetail = "该节点已全部完成";
            return;
        }

        foreach (var s in script.Steps)
        {
            if (s.Index >= start && s.Index <= end) s.Status = "";
        }

        IsRunning = true;
        IsWaitingManual = false;
        ManualPrompt = "";
        LogText = "";
        script.Steps[start].Status = "▶ 执行中";
        StatusHeadline = start == end
            ? $"执行节点：{script.Title} · 第 {start + 1} 步"
            : $"执行脚本：{script.Title}（第 {start + 1}–{end + 1} 步）";
        StatusDetail = "正在获取游戏运行环境并启动游戏（未开游戏时会按设置自动启动），请稍候…";

        var cfg = StoryContainerConfig.Load();
        SaveOptions();
        cfg = StoryContainerConfig.Load();
        var param = cfg.ToParam();
        param.Mode = "node";
        param.NodeId = script.Id;
        param.NodeStart = start;
        param.NodeEnd = end;

        _cts = new CancellationTokenSource();
        try
        {
            var result = await new TaskRunner().RunSoloTaskAsync(
                rt => new StoryContainerTask(rt, _allConfig), param, true, _cts.Token);

            if (result.Outcome == SoloTaskRunOutcome.Cancelled)
            {
                script.Steps[start].Status = "✗ 已停止";
                StatusHeadline = "已停止";
                StatusDetail = "已手动停止本次节点执行";
                return;
            }

            if (result.Outcome != SoloTaskRunOutcome.Completed)
            {
                script.Steps[start].Status = "✗ 失败";
                StatusHeadline = "启动失败";
                StatusDetail = result.ErrorMessage ?? "任务未能执行（可能已有任务在运行）";
                return;
            }

            var np = StoryNodeProgress.Load();
            if (string.Equals(np.Story, script.Id, StringComparison.OrdinalIgnoreCase) &&
                np.Status == "wait_manual")
            {
                var waitIndex = Math.Clamp(np.NextStep - 1, 0, script.Steps.Count - 1);
                for (var i = start; i < waitIndex; i++)
                    if (i >= 0 && i < script.Steps.Count) script.Steps[i].Status = "✓ 完成";
                script.Steps[waitIndex].Status = "⏸ 等待手动完成";
                IsWaitingManual = true;
                var stepLabel = np.Label ?? script.Steps[waitIndex].Label;
                var reason = string.IsNullOrWhiteSpace(np.Reason) ? "需手动完成" : np.Reason!;
                ManualPrompt = $"第 {waitIndex + 1} 步【{stepLabel}】需要在游戏里手动完成（{reason}）。\n" +
                               "做完后点下面的「我已完成，继续」，脚本会接着跑下一步。";
                StatusHeadline = "⏸ 等待你手动完成小游戏";
                StatusDetail = $"脚本：{script.Title} · 暂停在第 {waitIndex + 1} 步";
                return;
            }

            var taskResult = result.TaskResult;
            if (taskResult is not null && taskResult.Kind == SoloTaskResultKind.Failed)
            {
                var failIndex = np.Story == script.Id && np.Status == "error" ? np.NextStep : start;
                failIndex = Math.Clamp(failIndex, 0, script.Steps.Count - 1);
                script.Steps[failIndex].Status = "✗ 失败";
                StatusHeadline = "执行失败";
                StatusDetail = (string.IsNullOrWhiteSpace(result.ErrorMessage) ? taskResult.Message : result.ErrorMessage) ?? "未知原因";
                return;
            }

            for (var i = start; i <= end; i++) script.Steps[i].Status = "✓ 完成";
            StoryNodeProgress.Clear();
            StatusHeadline = "执行完成";
            StatusDetail = taskResult?.Message ?? $"{script.Title} 第 {start + 1}–{end + 1} 步完成";
        }
        catch (OperationCanceledException)
        {
            script.Steps[start].Status = "✗ 已停止";
            StatusHeadline = "已停止";
            StatusDetail = "已手动停止本次节点执行";
        }
        catch (Exception e)
        {
            script.Steps[start].Status = "✗ 失败";
            StatusHeadline = "执行异常";
            StatusDetail = e.Message;
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            IsRunning = false;
        }
    }
}

