using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.GameTask.SoloTask.Execution;
using BetterGenshinImpact.GameTask.StoryContainer;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.ViewModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterGenshinImpact.ViewModel.Pages;

/// <summary>「剧情容器」内置模块页面。</summary>
public partial class StoryContainerPageViewModel : ViewModel
{
    private readonly AllConfig _allConfig;
    private readonly TaskStopService _stopService;
    private bool _initializing;

    public ObservableCollection<StoryChoice> ClassicStories { get; } = [];
    public ObservableCollection<ActChoice> Acts { get; } = [];
    public string[] MoveModes { get; } = ["run", "walk", "dash"];

    [ObservableProperty] private bool _isClassicMode = true;
    [ObservableProperty] private bool _isActMode;
    [ObservableProperty] private bool _actRunMove = true;
    [ObservableProperty] private bool _followQuestMarker = true;
    [ObservableProperty] private string _moveMode = "run";
    [ObservableProperty] private bool _allowTeleport = true;
    [ObservableProperty] private bool _allowSwim;
    [ObservableProperty] private bool _allowFly;
    [ObservableProperty] private bool _allowClimb;
    [ObservableProperty] private bool _rememberStuck = true;
    [ObservableProperty] private double _arriveRadius = 25;
    [ObservableProperty] private double _retry = 1;
    [ObservableProperty] private double _maxSteps;
    [ObservableProperty] private bool _dryRun;
    [ObservableProperty] private bool _strictArrive = true;
    [ObservableProperty] private bool _stopOnError = true;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _statusText = "就绪：左侧勾选剧情/主线幕并设置运行选项，点击「开始运行」。";
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private string _logText = "";

    public StoryContainerPageViewModel(AllConfig allConfig, TaskStopService stopService)
    {
        _allConfig = allConfig;
        _stopService = stopService;
        LoadConfig();
        RefreshProgress();
    }

    public override void OnNavigatedTo()
    {
        StoryContainerEngine.LogEmitted += OnEngineLog;
        RefreshProgress();
    }

    public override void OnNavigatedFrom()
    {
        StoryContainerEngine.LogEmitted -= OnEngineLog;
        SaveConfig();
    }

    private void OnEngineLog(string line)
    {
        var app = Application.Current;
        if (app is null) return;
        app.Dispatcher.BeginInvoke(() => AppendLog(line));
    }

    private void AppendLog(string line)
    {
        var sb = new System.Text.StringBuilder(LogText.Length + line.Length + 2);
        sb.Append(LogText);
        if (sb.Length > 0) sb.Append('\n');
        sb.Append(line);
        var text = sb.ToString();
        if (text.Length > 60000) text = text[^60000..];
        LogText = text;
    }

    private void LoadConfig()
    {
        _initializing = true;
        var cfg = StoryContainerConfig.Load();
        IsClassicMode = !string.Equals(cfg.Mode, "act", StringComparison.OrdinalIgnoreCase);
        IsActMode = !IsClassicMode;
        ActRunMove = cfg.ActRunMove;
        FollowQuestMarker = cfg.FollowQuestMarker;
        MoveMode = string.IsNullOrWhiteSpace(cfg.MoveMode) ? "run" : cfg.MoveMode;
        AllowTeleport = cfg.AllowTeleport;
        AllowSwim = cfg.AllowSwim;
        AllowFly = cfg.AllowFly;
        AllowClimb = cfg.AllowClimb;
        RememberStuck = cfg.RememberStuck;
        ArriveRadius = cfg.ArriveRadius > 0 ? cfg.ArriveRadius : 25;
        Retry = cfg.Retry;
        MaxSteps = cfg.MaxSteps;
        DryRun = cfg.DryRun;
        StrictArrive = cfg.StrictArrive;
        StopOnError = cfg.StopOnError;

        ClassicStories.Clear();
        var onSet = new HashSet<string>(cfg.PlanOn, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in StoryContainerCatalog.ListClassicStories())
        {
            var item = new StoryChoice
            {
                Id = entry.Id,
                Name = entry.Name,
                Summary = $"{entry.Name} · {entry.NodeCount} 节点" + (string.IsNullOrEmpty(entry.Desc) ? "" : " · " + entry.Desc),
                IsSelected = onSet.Contains(entry.Id)
            };
            item.Changed = OnSelectionChanged;
            ClassicStories.Add(item);
        }

        Acts.Clear();
        var actSet = new HashSet<string>(cfg.ActPlan, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in StoryContainerCatalog.ListActs())
        {
            var item = new ActChoice
            {
                Id = entry.Id,
                Name = entry.Name,
                Summary = entry.Summary,
                IsSelected = actSet.Contains(entry.Id)
            };
            item.Changed = OnSelectionChanged;
            Acts.Add(item);
        }
        _initializing = false;
    }

    private void OnSelectionChanged()
    {
        if (_initializing) return;
        SaveConfig();
        RefreshProgress();
    }

    partial void OnIsClassicModeChanged(bool value)
    {
        if (_initializing) return;
        if (value) IsActMode = false;
        SaveConfig();
    }

    partial void OnIsActModeChanged(bool value)
    {
        if (_initializing) return;
        if (value) IsClassicMode = false;
        SaveConfig();
    }

    partial void OnActRunMoveChanged(bool value) => AutoSave();
    partial void OnFollowQuestMarkerChanged(bool value) => AutoSave();
    partial void OnMoveModeChanged(string value) => AutoSave();
    partial void OnAllowTeleportChanged(bool value) => AutoSave();
    partial void OnAllowSwimChanged(bool value) => AutoSave();
    partial void OnAllowFlyChanged(bool value) => AutoSave();
    partial void OnAllowClimbChanged(bool value) => AutoSave();
    partial void OnRememberStuckChanged(bool value) => AutoSave();
    partial void OnArriveRadiusChanged(double value) => AutoSave();
    partial void OnRetryChanged(double value) => AutoSave();
    partial void OnMaxStepsChanged(double value) => AutoSave();
    partial void OnDryRunChanged(bool value) => AutoSave();
    partial void OnStrictArriveChanged(bool value) => AutoSave();
    partial void OnStopOnErrorChanged(bool value) => AutoSave();

    private void AutoSave()
    {
        if (_initializing) return;
        SaveConfig();
    }

    private StoryContainerConfig BuildConfig()
    {
        return new StoryContainerConfig
        {
            Mode = IsActMode ? "act" : "classic",
            PlanOn = ClassicStories.Where(s => s.IsSelected).Select(s => s.Id).ToList(),
            PlanSkip = new Dictionary<string, List<int>>(),
            ActPlan = Acts.Where(a => a.IsSelected).Select(a => a.Id).ToList(),
            ActRunMove = ActRunMove,
            FollowQuestMarker = FollowQuestMarker,
            MoveMode = string.IsNullOrWhiteSpace(MoveMode) ? "run" : MoveMode,
            AllowTeleport = AllowTeleport,
            AllowSwim = AllowSwim,
            AllowFly = AllowFly,
            AllowClimb = AllowClimb,
            RememberStuck = RememberStuck,
            ArriveRadius = Math.Max(1, (int)Math.Round(ArriveRadius)),
            Retry = Math.Max(0, (int)Math.Round(Retry)),
            MaxSteps = Math.Max(0, (int)Math.Round(MaxSteps)),
            DryRun = DryRun,
            StrictArrive = StrictArrive,
            StopOnError = StopOnError
        };
    }

    private StoryContainerConfig SaveConfig()
    {
        var cfg = BuildConfig();
        cfg.Save();
        return cfg;
    }

    [RelayCommand]
    private void Refresh()
    {
        LoadConfig();
        RefreshProgress();
        StatusText = "已刷新剧情/主线幕列表";
    }

    private void RefreshProgress()
    {
        try
        {
            var p = AmberProgress.Load();
            var total = Acts.Count(a => a.IsSelected);
            var doneSelected = Acts.Count(a => a.IsSelected && p.Done.Contains(a.Id));
            var cur = string.IsNullOrEmpty(p.Current) ? "无" : p.Current;
            ProgressText = $"主线进度：已选 {total} 幕 / 已完成 {doneSelected} 幕（总完成 {p.Done.Count}） · 当前 {cur} · 状态 {p.Status}" +
                           (string.IsNullOrEmpty(p.LastError) ? "" : " · 上次错误：" + p.LastError);
        }
        catch
        {
            ProgressText = "主线进度：读取失败";
        }
    }

    [RelayCommand]
    private async Task OnRun()
    {
        await StartRunAsync(false, false);
    }

    [RelayCommand]
    private async Task OnContinueNext()
    {
        if (!IsActMode)
        {
            StatusText = "「继续下一幕」只在主线幕模式下使用";
            return;
        }
        await StartRunAsync(true, false);
    }

    [RelayCommand]
    private async Task OnResetProgress()
    {
        AmberProgress.Reset();
        RefreshProgress();
        StatusText = "已清空主线进度";
        await Task.CompletedTask;
    }

    [RelayCommand]
    private void OnStop()
    {
        if (!IsRunning) return;
        _stopService.StopAll(TaskStopReason.UserRequested);
        StatusText = "正在停止…";
    }

    [RelayCommand]
    private void OnOpenFolder()
    {
        try
        {
            Directory.CreateDirectory(StoryContainerPaths.UserRoot);
            Process.Start("explorer.exe", StoryContainerPaths.UserRoot.Replace('/', '\\'));
        }
        catch (Exception e)
        {
            StatusText = "打开目录失败：" + e.Message;
        }
    }

    private async Task StartRunAsync(bool actContinue, bool actReset)
    {
        if (IsRunning) return;
        var cfg = SaveConfig();
        var param = cfg.ToParam(actContinue, actReset);
        if (param.Mode == "act")
        {
            if (param.ActPlan.Count == 0)
            {
                StatusText = "请先勾选至少一幕主线幕";
                return;
            }
        }
        else if (param.PlanOn.Count == 0)
        {
            StatusText = "未勾选剧情，将使用兜底单剧本 story.json 运行";
        }

        LogText = "";
        IsRunning = true;
        StatusText = actContinue ? "正在继续主线幕…" : (actReset ? "正在从头运行…" : "正在运行…");
        try
        {
            var result = await new TaskRunner().RunSoloTaskAsync(
                rt => new StoryContainerTask(rt, _allConfig), param);
            var msg = result.TaskResult?.Message;
            if (string.IsNullOrWhiteSpace(msg)) msg = result.ErrorMessage ?? "";
            StatusText = result.Outcome switch
            {
                SoloTaskRunOutcome.Completed when result.TaskResult is { Kind: SoloTaskResultKind.Failed } => "失败：" + msg,
                SoloTaskRunOutcome.Completed => "完成：" + msg,
                SoloTaskRunOutcome.Cancelled => "已取消",
                SoloTaskRunOutcome.Rejected => "被拒绝：" + (result.ErrorMessage ?? "已有任务在运行"),
                _ => "异常结束：" + (result.ErrorMessage ?? msg)
            };
        }
        catch (Exception e)
        {
            StatusText = "启动失败：" + e.Message;
        }
        finally
        {
            IsRunning = false;
            RefreshProgress();
        }
    }
}

public partial class StoryChoice : ObservableObject
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Summary { get; set; } = "";
    public Action? Changed { get; set; }
    [ObservableProperty] private bool _isSelected;
    partial void OnIsSelectedChanged(bool value) => Changed?.Invoke();
}

public partial class ActChoice : ObservableObject
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Summary { get; set; } = "";
    public Action? Changed { get; set; }
    [ObservableProperty] private bool _isSelected;
    partial void OnIsSelectedChanged(bool value) => Changed?.Invoke();
}
