using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.ResinBoard;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.ViewModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace BetterGenshinImpact.ViewModel.Pages;

/// <summary>
///     「体力计划」看板：左边挑内容，右边排计划，底部算体力够不够。
///     <para>
///         和独立任务里的体力计划（<c>GameTask/ResinPlan</c>）不是一回事：那边是执行器，
///         这边只做排期和预算，不碰游戏。两边共用同一份内容清单和「20/40/60 体一档」的规则。
///     </para>
/// </summary>
public partial class ResinPlannerPageViewModel : ObservableObject, IViewModel
{
    private readonly GameRuntimeService _runtimeService;
    private readonly ResinBoardStore _store = ResinBoardStore.Instance;
    private readonly ResinTargetCatalog _catalog = ResinTargetCatalog.Instance;

    private ResinBoardState _state;
    private bool _loading;

    public ResinPlannerPageViewModel(GameRuntimeService runtimeService)
    {
        _runtimeService = runtimeService;
        _state = _store.Load();

        foreach (var party in _state.Parties)
        {
            Parties.Add(party);
        }

        RebuildPartyOptions();

        LoadError = _catalog.LoadError ?? "";
        HasLoadError = !string.IsNullOrEmpty(LoadError);

        OriginalResin = _state.EstimateOriginalAt(DateTimeOffset.Now);
        CondensedResin = _state.CondensedResin;

        RefreshFiltered();
        RebuildRows();
    }

    /// <summary>分类筛选的选项，第一项是全部。</summary>
    public IReadOnlyList<ResinCategoryOption> Categories { get; } =
    [
        new("", "全部"),
        new("artifact", "圣遗物"),
        new("talent", "天赋"),
        new("weapon", "武器"),
        new("leyline", "地脉花"),
        new("weekly", "周本"),
        new("boss", "首领")
    ];

    public ObservableCollection<ResinTargetItem> FilteredTargets { get; } = [];

    public ObservableCollection<ResinPlanRow> Rows { get; } = [];

    public ObservableCollection<PartyInfo> Parties { get; } = [];

    /// <summary>队伍配置页的卡片，比 <see cref="Parties" /> 多了头像、引用数和改名入口。</summary>
    public ObservableCollection<PartyCard> PartyCards { get; } = [];

    /// <summary>「副本 → 队伍」映射表，只列已经设过的那部分。</summary>
    public ObservableCollection<PartyMapRow> Mappings { get; } = [];

    /// <summary>还没设映射的副本，给「添加映射」下拉用。</summary>
    public ObservableCollection<ResinTarget> MappingCandidates { get; } = [];

    /// <summary>队伍下拉的选项，第一项是「当前队伍」（空值）。</summary>
    public ObservableCollection<PartyOption> PartyOptions { get; } = [];

    [ObservableProperty]
    private ResinCategoryOption _selectedCategory = new("", "全部");

    [ObservableProperty]
    private string _keyword = "";

    /// <summary>NumberBox 的 Value 是 double，这里跟着用 double，计算时再取整。</summary>
    [ObservableProperty]
    private double _originalResin;

    [ObservableProperty]
    private double _condensedResin;

    [ObservableProperty]
    private string _summaryText = "还没有选内容";

    [ObservableProperty]
    private string _gapText = "";

    [ObservableProperty]
    private bool _isCovered;

    [ObservableProperty]
    private string _resinHint = "";

    [ObservableProperty]
    private string _filteredCountText = "";

    [ObservableProperty]
    private string _loadError = "";

    [ObservableProperty]
    private bool _hasLoadError;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>可支付点数，用来给进度条用。</summary>
    [ObservableProperty]
    private double _coverage;

    public bool HasRows => Rows.Count > 0;

    public bool HasNoRows => Rows.Count == 0;

    partial void OnSelectedCategoryChanged(ResinCategoryOption value) => RefreshFiltered();

    partial void OnKeywordChanged(string value) => RefreshFiltered();

    partial void OnOriginalResinChanged(double value) => Recalculate();

    partial void OnCondensedResinChanged(double value) => Recalculate();

    private void RefreshFiltered()
    {
        foreach (var item in FilteredTargets) item.PropertyChanged -= OnTargetItemChanged;
        FilteredTargets.Clear();

        foreach (var target in _catalog.Search(Keyword, SelectedCategory.Key))
        {
            // 每项都带着自己的映射队伍，下拉就地改，不切页也不用先加计划
            var item = new ResinTargetItem(target) { MappedParty = _state.MapParty(target.Id) };
            item.PropertyChanged += OnTargetItemChanged;
            FilteredTargets.Add(item);
        }

        FilteredCountText = $"共 {FilteredTargets.Count} 项，点一下加入计划";
    }

    /// <summary>左栏下拉改了队伍：写进映射、同步已在计划里的同一副本，并立即落盘。</summary>
    private void OnTargetItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ResinTargetItem.MappedParty) || sender is not ResinTargetItem item) return;

        var party = item.MappedParty ?? "";
        if (string.IsNullOrEmpty(party))
        {
            _state.PartyMap.Remove(item.Target.Id);
        }
        else
        {
            _state.PartyMap[item.Target.Id] = party;
        }

        // 计划里已经有这项的话跟着换队，避免「映射改了、计划行还是旧队」
        var row = Rows.FirstOrDefault(r => r.Target.Id == item.Target.Id);
        if (row is not null) row.PartyName = party;

        Save();
        StatusText = string.IsNullOrEmpty(party)
            ? $"{item.Name}：跟随当前队伍"
            : $"{item.Name} → {party}";
    }

    [RelayCommand]
    private void AddTarget(ResinTargetItem? item)
    {
        if (item is null) return;

        var target = item.Target;
        var row = Rows.FirstOrDefault(r => r.Target.Id == target.Id);
        if (row is not null)
        {
            row.Count += 1;
            return;
        }

        // 存档里存过队伍就沿用（用户可能在计划页单独改过），否则用左栏设的映射
        var entry = _state.Entries.FirstOrDefault(e => e.TargetId == target.Id);
        var party = string.IsNullOrEmpty(entry?.PartyName) ? item.MappedParty : entry!.PartyName;
        var created = new ResinPlanRow(target, party ?? "") { Count = entry?.Count ?? 1 };
        created.PropertyChanged += OnRowChanged;
        Rows.Add(created);
        Recalculate();
    }

    [RelayCommand]
    private void RemoveRow(ResinPlanRow? row)
    {
        if (row is null) return;
        row.PropertyChanged -= OnRowChanged;
        Rows.Remove(row);
        Recalculate();
    }

    [RelayCommand]
    private void ClearRows()
    {
        foreach (var row in Rows) row.PropertyChanged -= OnRowChanged;
        Rows.Clear();
        Recalculate();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ResinPlanRow.Count) or nameof(ResinPlanRow.PartyName))
        {
            Recalculate();
        }
    }

    /// <summary>选中行的次数 +1；列表里双击也能加。</summary>
    [RelayCommand]
    private void Increase(ResinPlanRow? row)
    {
        if (row is null) return;
        row.Count = Math.Min(99, row.Count + 1);
    }

    [RelayCommand]
    private void Decrease(ResinPlanRow? row)
    {
        if (row is null || row.Count <= 1) return;
        row.Count -= 1;
    }

    private void RebuildPartyOptions()
    {
        PartyOptions.Clear();
        PartyOptions.Add(new PartyOption("", "当前队伍"));
        foreach (var party in Parties)
        {
            PartyOptions.Add(new PartyOption(party.Name, party.Name));
        }

        RebuildPartyCards();
        RebuildMappings();
    }

    /// <summary>队伍卡片：成员头像 + 引用数，引用数按计划行和映射表一起算。</summary>
    private void RebuildPartyCards()
    {
        PartyCards.Clear();
        foreach (var party in Parties)
        {
            PartyCards.Add(new PartyCard(party, LoadAvatar, OnPartyRenamed));
        }

        RefreshPartyUsage();
    }

    private void RefreshPartyUsage()
    {
        foreach (var card in PartyCards)
        {
            var inPlan = Rows.Count(r => r.PartyName == card.Name);
            var inMap = _state.PartyMap.Count(kv => kv.Value == card.Name);
            card.UsageText = inPlan + inMap == 0
                ? "还没被引用"
                : $"计划 {inPlan} 项 · 映射 {inMap} 个副本";
        }
    }

    /// <summary>映射表只列已经设过的副本，按分类再按名字排，一屏能看全。</summary>
    private void RebuildMappings()
    {
        foreach (var row in Mappings) row.PropertyChanged -= OnMappingChanged;
        Mappings.Clear();

        foreach (var kv in _state.PartyMap.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var target = _catalog.Find(kv.Key);
            if (target is null) continue;

            var row = new PartyMapRow(target, kv.Value);
            row.PropertyChanged += OnMappingChanged;
            Mappings.Add(row);
        }

        MappingCandidates.Clear();
        foreach (var target in _catalog.All.Where(t => !_state.PartyMap.ContainsKey(t.Id)))
        {
            MappingCandidates.Add(target);
        }

        RefreshPartyUsage();
    }

    private void OnMappingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PartyMapRow.MappedParty) || sender is not PartyMapRow row) return;

        var party = row.MappedParty ?? "";
        if (string.IsNullOrEmpty(party))
        {
            _state.PartyMap.Remove(row.Target.Id);
        }
        else
        {
            _state.PartyMap[row.Target.Id] = party;
        }

        // 左栏下拉和计划行都要跟着变，避免三处显示不一致
        var item = FilteredTargets.FirstOrDefault(i => i.Target.Id == row.Target.Id);
        if (item is not null) item.MappedParty = party;

        var planRow = Rows.FirstOrDefault(r => r.Target.Id == row.Target.Id);
        if (planRow is not null) planRow.PartyName = party;

        Save();
        RefreshPartyUsage();
    }

    /// <summary>给还没设映射的副本加一条，默认用第一支队伍。</summary>
    [RelayCommand]
    private void AddMapping(ResinTarget? target)
    {
        if (target is null) return;
        if (Parties.Count == 0)
        {
            StatusText = "先新建一支队伍，再设映射";
            return;
        }

        _state.PartyMap[target.Id] = Parties[0].Name;
        RebuildMappings();
        Save();
    }

    [RelayCommand]
    private void RemoveMapping(PartyMapRow? row)
    {
        if (row is null) return;
        _state.PartyMap.Remove(row.Target.Id);

        var item = FilteredTargets.FirstOrDefault(i => i.Target.Id == row.Target.Id);
        if (item is not null) item.MappedParty = "";

        RebuildMappings();
        Save();
    }

    /// <summary>队伍改名：计划行、映射表、左栏下拉里的旧名字一起换掉。</summary>
    private void OnPartyRenamed(PartyCard card, string oldName, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            card.Name = oldName;
            StatusText = "队伍名不能为空";
            return;
        }

        if (Parties.Any(p => p.Name == newName && !ReferenceEquals(p, card.Model)))
        {
            card.Name = oldName;
            StatusText = $"已经有叫「{newName}」的队伍了";
            return;
        }

        foreach (var row in Rows.Where(r => r.PartyName == oldName)) row.PartyName = newName;

        foreach (var key in _state.PartyMap.Where(kv => kv.Value == oldName).Select(kv => kv.Key).ToList())
        {
            _state.PartyMap[key] = newName;
        }

        foreach (var item in FilteredTargets.Where(i => i.MappedParty == oldName)) item.MappedParty = newName;

        RebuildPartyOptions();
        Save();
        StatusText = $"{oldName} → {newName}";
    }

    /// <summary>队伍成员头像，取游戏一览里随包发布的那套；没有图时卡片上显示首字。</summary>
    private static ImageSource? LoadAvatar(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var file = Path.Combine(Global.StartUpPath, "Core", "GameOverview", "Assets", "avatars", $"{name}.png");
        if (!File.Exists(file)) return null;

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(file);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception e)
        {
            Log.Debug(e, "加载队伍成员头像失败：{Name}", name);
            return null;
        }
    }

    private void RebuildRows()
    {
        foreach (var row in Rows) row.PropertyChanged -= OnRowChanged;
        Rows.Clear();

        foreach (var entry in _state.Entries)
        {
            var target = _catalog.Find(entry.TargetId);
            if (target is null) continue; // 数据重建后 id 变了，直接丢

            var row = new ResinPlanRow(target, entry.PartyName) { Count = Math.Max(1, entry.Count) };
            row.PropertyChanged += OnRowChanged;
            Rows.Add(row);
        }

        Recalculate();
    }

    private void Recalculate()
    {
        var original = (int)Math.Round(OriginalResin);
        var condensed = (int)Math.Round(CondensedResin);
        var summary = ResinBoardCalculator.Summarize(
            Rows.Select(r => (r.Target, r.Count)),
            original,
            condensed);

        IsCovered = summary.Covered;
        Coverage = summary.TotalPoints == 0 ? 0 : Math.Min(1, summary.AvailablePoints / (double)summary.TotalPoints);

        SummaryText = summary.TotalRuns == 0
            ? "还没有选内容"
            : $"{summary.TotalRuns} 次 · 共 {summary.TotalPoints} 体";

        GapText = summary.TotalRuns == 0
            ? ""
            : summary.Covered
                ? $"够用，剩 {summary.AvailablePoints - summary.TotalPoints} 体"
                : $"缺 {summary.GapPoints} 体";

        ResinHint = summary.TotalRuns == 0
            ? $"现有 {original} + 浓缩 {condensed}×60 = {summary.AvailablePoints} 体"
            : summary.Covered
                ? $"够用，还剩 {summary.AvailablePoints - summary.TotalPoints} 体"
                : $"自然回复约 {FormatSpan(summary.RecoverTime)}"
                  + (summary.CondensedToCraft > 0 ? $" · 或合成 {summary.CondensedToCraft} 个浓缩" : "");

        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(HasNoRows));
        RefreshPartyUsage();
    }

    private static string FormatSpan(TimeSpan span)
    {
        if (span <= TimeSpan.Zero) return "0 分";
        var days = (int)span.TotalDays;
        if (days > 0) return $"{days} 天 {span.Hours} 时";
        if (span.Hours > 0) return $"{span.Hours} 时 {span.Minutes} 分";
        return $"{span.Minutes} 分";
    }

    /// <summary>保存计划；树脂快照同时落盘，下次打开按时间推算。</summary>
    [RelayCommand]
    private void Save()
    {
        _state.Entries = Rows.Select(r => new ResinPlanEntry
        {
            TargetId = r.Target.Id,
            Count = r.Count,
            PartyName = r.PartyName
        }).ToList();

        _state.Parties = Parties.ToList();
        _state.OriginalResin = (int)Math.Round(OriginalResin);
        _state.CondensedResin = (int)Math.Round(CondensedResin);
        _state.ResinReadAt = DateTimeOffset.Now;
        ResinBoardStore.Prune(_state, _catalog.All);
        _store.Save(_state);

        StatusText = $"已保存 · {DateTime.Now:HH:mm:ss}";
    }

    /// <summary>
    ///     打开大地图读原粹和浓缩，读完自动关图。
    ///     <para>树脂挂在游戏大地图顶栏，所以不再要求「在主界面」；只要游戏在跑就能读。</para>
    /// </summary>
    [RelayCommand]
    private async Task ReadResinFromGameAsync()
    {
        var runtime = _runtimeService.Current;
        if (runtime is null)
        {
            StatusText = "请先启动游戏";
            return;
        }

        IsBusy = true;
        StatusText = "正在打开地图读取…";
        try
        {
            var snapshot = await BigMapResinReader.ReadAsync(runtime, CancellationToken.None);
            if (snapshot is null)
            {
                StatusText = "没读出来：大地图顶栏没认出树脂图标，可以稍后重试或手动填";
                return;
            }

            OriginalResin = snapshot.Original;
            CondensedResin = snapshot.Condensed ?? 0;

            // 读数立刻落盘，下次打开才有「8 分钟一点」的基准
            _state.OriginalResin = snapshot.Original;
            _state.CondensedResin = snapshot.Condensed ?? 0;
            _state.ResinReadAt = DateTimeOffset.Now;
            _store.Save(_state);

            StatusText = snapshot.Condensed is { } condensed
                ? $"已读取：原粹 {snapshot.Original}/{snapshot.Max} · 浓缩 {condensed}"
                : $"已读取：原粹 {snapshot.Original}/{snapshot.Max} · 没有浓缩";
        }
        catch (Exception e)
        {
            StatusText = $"读取失败：{e.Message}";
            Log.Warning(e, "读取树脂失败");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>是否正在跑计划；跑的时候禁用改计划相关的按钮。</summary>
    [ObservableProperty]
    private bool _isExecuting;

    [ObservableProperty]
    private string _executionText = "";

    /// <summary>执行日志，一行一项。</summary>
    public ObservableCollection<string> ExecutionLines { get; } = [];

    /// <summary>
    ///     把计划交给执行器逐项跑：秘境进本、首领讨伐、地脉花，队伍跟着行一起带下去。
    /// </summary>
    [RelayCommand]
    private async Task RunPlanAsync()
    {
        if (Rows.Count == 0)
        {
            StatusText = "计划是空的，先从左栏加点内容";
            return;
        }

        if (_runtimeService.Current is not { } runtime)
        {
            StatusText = "请先启动游戏再执行";
            return;
        }

        // 执行用的就是当前界面这份，先落盘，中途崩了也能恢复
        Save();

        var entries = _state.Entries.ToList();
        ExecutionLines.Clear();
        ExecutionText = $"共 {entries.Count} 项";
        StatusText = "执行中，执行期间请不要操作游戏";
        IsExecuting = true;
        IsBusy = true;

        try
        {
            var runner = new ResinBoardRunner(runtime, ConfigService.Config!);
            var lines = await runner.RunAsync(entries, id => _catalog.Find(id), Report, CancellationToken.None);

            var done = lines.Count(l => l.Succeeded == true);
            var failed = lines.Count(l => l.Succeeded == false);
            var skipped = lines.Count(l => l.Succeeded is null);

            // 跑完把消耗从看板上扣掉，不然数字还停在执行前，下次排计划会重复算
            ApplySpentResin(lines.Where(l => l.Succeeded == true).Sum(l => l.Points));

            ExecutionText = $"结束：完成 {done} · 失败 {failed} · 跳过 {skipped}";
            StatusText = $"{ExecutionText}（树脂已按计划扣减，要精确可再点「读取游戏」）";
        }
        catch (Exception e)
        {
            ExecutionText = $"执行中断：{e.Message}";
            StatusText = ExecutionText;
            Log.Warning(e, "体力计划执行中断");
        }
        finally
        {
            IsExecuting = false;
            IsBusy = false;
        }
    }

    /// <summary>
    ///     执行成功后按计划扣减读数：先扣原粹，不够的部分按 60 点一个折浓缩。
    ///     这样看板上的数字和游戏里大致对得上，不用再手动改一遍。
    /// </summary>
    private void ApplySpentResin(int spent)
    {
        if (spent <= 0) return;

        var original = (int)Math.Round(OriginalResin);
        var condensed = (int)Math.Round(CondensedResin);

        if (spent <= original)
        {
            original -= spent;
        }
        else
        {
            var rest = spent - original;
            original = 0;
            condensed = Math.Max(0, condensed - (int)Math.Ceiling(rest / 60.0));
        }

        OriginalResin = original;
        CondensedResin = condensed;

        _state.OriginalResin = original;
        _state.CondensedResin = condensed;
        _state.ResinReadAt = DateTimeOffset.Now;
        _store.Save(_state);
    }

    /// <summary>执行器在任务线程回调，这里切回 UI 线程写日志。</summary>
    private void Report(ResinRunLine line)
    {
        var text = $"{line.Name}：{line.Message}";
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ExecutionLines.Add(text);
            return;
        }

        dispatcher.Invoke(() => ExecutionLines.Add(text));
    }

    /// <summary>把最后读数按 8 分钟一点推到当前时刻。</summary>
    [RelayCommand]
    private void RefreshByTime()
    {
        OriginalResin = _state.EstimateOriginalAt(DateTimeOffset.Now);
        ResinHint = $"按 8 分钟 1 点推算 · 回满还要 {FormatSpan(_state.TimeToFull(DateTimeOffset.Now))}";
    }

    /// <summary>新增一支队伍（名字手填，成员后续可读游戏）。</summary>
    [RelayCommand]
    private void AddParty()
    {
        var index = Parties.Count + 1;
        var name = $"队伍 {index}";
        while (Parties.Any(p => p.Name == name)) name = $"队伍 {++index}";
        Parties.Add(new PartyInfo { Name = name });
        RebuildPartyOptions();
    }

    [RelayCommand]
    private void RemoveParty(PartyInfo? party)
    {
        if (party is null) return;
        Parties.Remove(party);

        // 计划里引用了这支队的地方一起清掉，避免留下无效队伍名
        foreach (var row in Rows.Where(r => r.PartyName == party.Name))
        {
            row.PartyName = "";
        }

        // 左栏映射里也不能留死名字
        foreach (var key in _state.PartyMap.Where(kv => kv.Value == party.Name).Select(kv => kv.Key).ToList())
        {
            _state.PartyMap.Remove(key);
        }

        foreach (var item in FilteredTargets.Where(i => i.MappedParty == party.Name))
        {
            item.MappedParty = "";
        }

        RebuildPartyOptions();
    }
}

/// <summary>队伍下拉项。</summary>
public sealed record PartyOption(string Value, string Text)
{
    public override string ToString() => Text;
}

/// <summary>队伍卡片上的一个成员头像；没有图片时用名字首字顶上。</summary>
public sealed class AvatarSlot
{
    public AvatarSlot(string name, ImageSource? image)
    {
        Name = name;
        Image = image;
        Initial = string.IsNullOrEmpty(name) ? "·" : name[..1];
    }

    public string Name { get; }

    public ImageSource? Image { get; }

    public string Initial { get; }

    public bool HasImage => Image is not null;
}

/// <summary>
///     队伍配置里的一张卡：队伍本身 + 四个成员头像 + 被引用次数。
///     <para>改名走回调，由页面统一处理计划行、映射表和存档，卡片自己不改存档。</para>
/// </summary>
public partial class PartyCard : ObservableObject
{
    private readonly Action<PartyCard, string, string> _onRenamed;
    private readonly bool _initializing = true;

    public PartyCard(PartyInfo model, Func<string, ImageSource?> loadAvatar, Action<PartyCard, string, string> onRenamed)
    {
        Model = model;
        _onRenamed = onRenamed;
        _name = model.Name;

        // 固定四个槽位：不满四人时后面几个留空圈，一眼能看出队伍没满
        for (var i = 0; i < 4; i++)
        {
            var member = i < model.Members.Count ? model.Members[i] : "";
            Members.Add(new AvatarSlot(member, string.IsNullOrEmpty(member) ? null : loadAvatar(member)));
        }

        _initializing = false;
    }

    public PartyInfo Model { get; }

    /// <summary>固定四个槽位，缺的显示成空格子，一眼能看出队伍没满。</summary>
    public List<AvatarSlot> Members { get; } = [];

    [ObservableProperty]
    private string _name = "";

    [ObservableProperty]
    private string _usageText = "";

    public string MemberText => Model.MemberText;

    public bool HasMembers => Model.Members.Count > 0;

    partial void OnNameChanged(string value)
    {
        if (_initializing) return;

        var oldName = Model.Name;
        if (oldName == value) return;

        _onRenamed(this, oldName, value);
        if (Name != oldName)
        {
            Model.Name = Name;
            OnPropertyChanged(nameof(MemberText));
        }
    }
}

/// <summary>「副本 → 队伍」映射表里的一行。</summary>
public partial class PartyMapRow : ObservableObject
{
    public PartyMapRow(ResinTarget target, string party)
    {
        Target = target;
        _mappedParty = party;
    }

    public ResinTarget Target { get; }

    public string Name => Target.Name;

    public string CategoryText => Target.CategoryText;

    [ObservableProperty]
    private string _mappedParty = "";
}

/// <summary>
///     左栏列表的一项：内容本身 + 这个副本的默认队伍。
///     <para><see cref="MappedParty" /> 改了会写回存档，与计划行互相独立。</para>
/// </summary>
public partial class ResinTargetItem : ObservableObject
{
    public ResinTargetItem(ResinTarget target)
    {
        Target = target;
    }

    public ResinTarget Target { get; }

    /// <summary>默认队伍名，空串＝跟随当前队伍。</summary>
    [ObservableProperty]
    private string _mappedParty = "";

    public string Name => Target.Name;

    public string CategoryText => Target.CategoryText;

    public string ResinText => $"{Target.Resin} 体";

    public bool HasMappedParty => !string.IsNullOrEmpty(MappedParty);

    partial void OnMappedPartyChanged(string value) => OnPropertyChanged(nameof(HasMappedParty));
}

/// <summary>分类下拉项。</summary>
public sealed record ResinCategoryOption(string Key, string Text)
{
    public override string ToString() => Text;
}

/// <summary>计划里的一行。</summary>
public partial class ResinPlanRow : ObservableObject
{
    public ResinPlanRow(ResinTarget target, string partyName = "")
    {
        Target = target;
        _partyName = partyName;
    }

    public ResinTarget Target { get; }

    [ObservableProperty]
    private int _count = 1;

    [ObservableProperty]
    private string _partyName = "";

    public string Name => Target.Name;

    public string CategoryText => Target.CategoryText;

    public string Country => Target.Country;

    public string ResinText => $"{Target.Resin} 体/次";

    public int Subtotal => Target.Resin * Count;

    partial void OnCountChanged(int value) => OnPropertyChanged(nameof(Subtotal));
}
