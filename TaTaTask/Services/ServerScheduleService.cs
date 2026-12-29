using Microsoft.EntityFrameworkCore;
using TaTaTask.Client.Services;
using TaTaTask.Data;
using TaTaTask.Models;
using TaTaTask.Models.Dtos;
using TaTaTask.Models.Entities;
using TaTaTask.Models.Enums;

namespace TaTaTask.Services;

/// <summary>
/// 日程服务端实现：周规则 CRUD、每日惰性物化、今日视图、子步骤推进、未完成处置、历史。
/// 「今天」一律按用户时区判定（见 <see cref="UserTime"/>）。
/// </summary>
public class ServerScheduleService : IScheduleService
{
    private readonly AppDbContext _db;
    private readonly ICurrentUser _current;

    public ServerScheduleService(AppDbContext db, ICurrentUser current)
    {
        _db = db;
        _current = current;
    }

    private int Uid => _current.UserId ?? 0;

    private TimeZoneInfo? _tz;
    private string? _tzId;

    private async Task<(TimeZoneInfo Tz, string Id)> GetTzAsync()
    {
        if (_tz is not null) return (_tz, _tzId!);
        var id = await _db.Users.Where(u => u.Id == Uid).Select(u => u.TimeZoneId).FirstOrDefaultAsync();
        _tzId = string.IsNullOrWhiteSpace(id) ? UserTime.DefaultTimeZoneId : id;
        _tz = UserTime.Resolve(_tzId);
        return (_tz, _tzId);
    }

    // ==================== 周规则 ====================

    public async Task<List<ScheduleRuleDto>> GetRulesAsync()
    {
        var rules = await _db.ScheduleRules.Include(r => r.Steps)
            .Where(r => r.UserId == Uid)
            .OrderBy(r => r.StartTime).ThenBy(r => r.SortOrder).ThenBy(r => r.Id)
            .ToListAsync();
        return rules.Select(ToRuleDto).ToList();
    }

    public async Task<ScheduleRuleDto?> CreateRuleAsync(SaveScheduleRuleRequest request)
    {
        Validate(request);

        var now = DateTime.UtcNow;
        var rule = new ScheduleRule
        {
            UserId = Uid,
            Title = request.Title.Trim(),
            Mode = request.Mode,
            UnfinishedPolicy = request.UnfinishedPolicy,
            DaysOfWeek = request.DaysOfWeek & ScheduleDays.All,
            StartTime = request.StartTime,
            EndTime = request.EndTime,
            Tags = TagUtil.Normalize(request.Tags),
            IsActive = request.IsActive,
            StartDate = request.StartDate,
            EndDate = request.EndDate,
            SortOrder = request.SortOrder,
            CreatedAt = now,
            UpdatedAt = now,
        };
        ApplyTemplateSteps(rule, request.Steps);

        _db.ScheduleRules.Add(rule);
        await _db.SaveChangesAsync();
        return ToRuleDto(rule);
    }

    public async Task<ScheduleRuleDto?> UpdateRuleAsync(int id, SaveScheduleRuleRequest request)
    {
        Validate(request);

        var rule = await _db.ScheduleRules.Include(r => r.Steps)
            .FirstOrDefaultAsync(r => r.Id == id && r.UserId == Uid);
        if (rule is null) return null;

        rule.Title = request.Title.Trim();
        rule.Mode = request.Mode;
        rule.UnfinishedPolicy = request.UnfinishedPolicy;
        rule.DaysOfWeek = request.DaysOfWeek & ScheduleDays.All;
        rule.StartTime = request.StartTime;
        rule.EndTime = request.EndTime;
        rule.Tags = TagUtil.Normalize(request.Tags);
        rule.IsActive = request.IsActive;
        rule.StartDate = request.StartDate;
        rule.EndDate = request.EndDate;
        rule.SortOrder = request.SortOrder;
        rule.UpdatedAt = DateTime.UtcNow;

        ApplyTemplateSteps(rule, request.Steps);

        await _db.SaveChangesAsync();
        return ToRuleDto(rule);
    }

    public async Task<bool> DeleteRuleAsync(int id)
    {
        var rule = await _db.ScheduleRules.FirstOrDefaultAsync(r => r.Id == id && r.UserId == Uid);
        if (rule is null) return false;

        // 历史日程项保留（FK 为 SetNull），生成的卡也原样留在看板
        _db.ScheduleRules.Remove(rule);
        await _db.SaveChangesAsync();
        return true;
    }

    private static void Validate(SaveScheduleRuleRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Title)) throw new InvalidOperationException("标题不能为空");
        if ((r.DaysOfWeek & ScheduleDays.All) == 0) throw new InvalidOperationException("至少要选择一天");
        if (r.EndTime <= r.StartTime) throw new InvalidOperationException("结束时间必须晚于开始时间");
        if (r.Mode == ScheduleRuleMode.Pick && TagUtil.Split(r.Tags).Length == 0)
            throw new InvalidOperationException("挑选模式必须至少设置一个标签");
        if (r.StartDate is { } sd && r.EndDate is { } ed && ed < sd)
            throw new InvalidOperationException("结束日期不能早于开始日期");
    }

    private static void ApplyTemplateSteps(ScheduleRule rule, List<string> steps)
    {
        rule.Steps.Clear();
        var order = 0;
        foreach (var title in steps.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()))
        {
            rule.Steps.Add(new ScheduleRuleStep { Title = title, SortOrder = ++order });
        }
    }

    // ==================== 今日日程 ====================

    public async Task<TodayScheduleDto> GetTodayAsync()
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);
        await MaterializeAsync(today);
        return await BuildTodayAsync(today, tz, tzId);
    }

    /// <summary>每日物化：把今天命中的规则补齐成日程项。以 (UserId, Date, RuleId) 唯一索引保证幂等。</summary>
    private async Task MaterializeAsync(DateOnly date)
    {
        var now = DateTime.UtcNow;

        // 1. 先清理「当日作废」策略的过往未完成生成任务（即使该规则今天不命中，跨天即清理）
        var pastDiscardEntries = await _db.ScheduleEntries
            .Include(e => e.Rule)
            .Include(e => e.TodoItem)
            .Where(e => e.UserId == Uid
                && e.Date < date
                && e.HandledAt == null
                && (e.State == ScheduleEntryState.Pending || e.State == ScheduleEntryState.Scheduled)
                && e.Rule != null
                && e.Rule.Mode == ScheduleRuleMode.Generate
                && e.Rule.UnfinishedPolicy == ScheduleUnfinishedPolicy.Discard)
            .ToListAsync();

        if (pastDiscardEntries.Count > 0)
        {
            foreach (var past in pastDiscardEntries)
            {
                if (past.TodoItem is { } pastTask)
                {
                    if (pastTask.Status == TodoStatus.Done)
                    {
                        past.State = ScheduleEntryState.Completed;
                        past.CompletedAt ??= pastTask.DoneAt ?? now;
                    }
                    else
                    {
                        if (pastTask.SourceRuleId == past.RuleId)
                        {
                            await TaskLinkService.DetachLinkedStepsAsync(_db, Uid, pastTask.Id, now);
                            past.TitleSnapshot = pastTask.Title;
                            past.IsTaskDeleted = true;
                            past.TodoItem = null;
                            past.TodoItemId = null;
                            _db.TodoItems.Remove(pastTask);
                        }
                        past.HandledAt = now;
                    }
                }
                else
                {
                    past.HandledAt = now;
                }
                past.UpdatedAt = now;
            }
            await _db.SaveChangesAsync();
        }

        var dowBit = ScheduleDays.Bit(date.DayOfWeek);
        var rules = await _db.ScheduleRules.Include(r => r.Steps)
            .Where(r => r.UserId == Uid && r.IsActive
                && (r.DaysOfWeek & dowBit) != 0
                && (r.StartDate == null || r.StartDate <= date)
                && (r.EndDate == null || r.EndDate >= date))
            .OrderBy(r => r.StartTime).ThenBy(r => r.SortOrder).ThenBy(r => r.Id)
            .ToListAsync();
        if (rules.Count == 0) return;

        var existingEntries = await _db.ScheduleEntries
            .Include(e => e.Steps).ThenInclude(s => s.TodoStep)
            .Include(e => e.TodoItem).ThenInclude(t => t!.Steps)
            .Where(e => e.UserId == Uid && e.Date == date && e.RuleId != null)
            .ToListAsync();

        var genRuleIds = rules.Where(r => r.Mode == ScheduleRuleMode.Generate).Select(r => r.Id).ToList();

        // 供「自动顺延」与「手动确认」策略查询同源未完成任务与过往未处理条目
        var activeGeneratedByRule = genRuleIds.Count == 0
            ? new Dictionary<int, TodoItem>()
            : (await _db.TodoItems.Include(t => t.Steps)
                .Where(t => t.UserId == Uid
                    && t.SourceRuleId != null
                    && genRuleIds.Contains(t.SourceRuleId.Value)
                    && !t.IsArchived
                    && t.Status != TodoStatus.Done
                    && t.Status != TodoStatus.Frozen)
                .OrderByDescending(t => t.CreatedAt)
                .ToListAsync())
                .GroupBy(t => t.SourceRuleId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

        var unhandledPastByRule = genRuleIds.Count == 0
            ? new Dictionary<int, List<ScheduleEntry>>()
            : (await _db.ScheduleEntries
                .Include(e => e.TodoItem)
                .Where(e => e.UserId == Uid
                    && e.Date < date
                    && e.HandledAt == null
                    && (e.State == ScheduleEntryState.Pending || e.State == ScheduleEntryState.Scheduled)
                    && e.RuleId != null
                    && genRuleIds.Contains(e.RuleId.Value))
                .ToListAsync())
                .GroupBy(e => e.RuleId!.Value)
                .ToDictionary(g => g.Key, g => g.ToList());

        var ruleById = rules.ToDictionary(r => r.Id);
        var dirty = false;
        int? nextSort = null;

        async Task<int> AllocateSortOrderAsync()
        {
            nextSort ??= await _db.TodoItems
                .Where(t => t.UserId == Uid && t.Status == TodoStatus.NotStarted)
                .Select(t => (int?)t.SortOrder).MaxAsync() ?? 0;
            nextSort = nextSort.Value + 1;
            return nextSort.Value;
        }

        bool HasPendingPastForRule(int ruleId)
            => unhandledPastByRule.TryGetValue(ruleId, out var list)
               && list.Any(p => p.TodoItem is null || p.TodoItem.Status != TodoStatus.Done);

        void MarkPastHandledForTask(int ruleId, int todoItemId)
        {
            if (!unhandledPastByRule.TryGetValue(ruleId, out var list)) return;
            foreach (var p in list.Where(p => p.TodoItemId == todoItemId && p.HandledAt is null))
            {
                p.HandledAt = now;
                p.UpdatedAt = now;
                dirty = true;
            }
        }

        async Task PopulateByPolicyAsync(ScheduleEntry entry, ScheduleRule rule)
        {
            switch (rule.UnfinishedPolicy)
            {
                case ScheduleUnfinishedPolicy.CarryOver:
                    if (activeGeneratedByRule.TryGetValue(rule.Id, out var carryTask))
                    {
                        AttachExistingTaskToEntry(entry, carryTask, now);
                        MarkPastHandledForTask(rule.Id, carryTask.Id);
                    }
                    else
                    {
                        PopulateGeneratedTask(entry, rule, await AllocateSortOrderAsync(), now);
                    }
                    break;

                case ScheduleUnfinishedPolicy.Prompt:
                    if (HasPendingPastForRule(rule.Id))
                    {
                        entry.State = ScheduleEntryState.Pending;
                    }
                    else
                    {
                        PopulateGeneratedTask(entry, rule, await AllocateSortOrderAsync(), now);
                    }
                    break;

                case ScheduleUnfinishedPolicy.Discard:
                case ScheduleUnfinishedPolicy.KeepAndRecreate:
                default:
                    PopulateGeneratedTask(entry, rule, await AllocateSortOrderAsync(), now);
                    break;
            }
        }

        // 规则改了时段 / 模式 / 生成模板 → 把今天**还没动过**的条目同步成最新配置；
        // 已经推进过（勾过步骤 / 任务已开始 / 已完成 / 已跳过）的条目保留当时的事实，不改历史。
        foreach (var entry in existingEntries)
        {
            if (entry.RuleId is not { } rid || !ruleById.TryGetValue(rid, out var rule)) continue;
            if (!IsUntouched(entry)) continue;

            if (entry.StartTime != rule.StartTime || entry.EndTime != rule.EndTime)
            {
                entry.StartTime = rule.StartTime;
                entry.EndTime = rule.EndTime;
                entry.UpdatedAt = now;
                dirty = true;
            }

            if (rule.Mode == ScheduleRuleMode.Generate)
            {
                if (entry.State == ScheduleEntryState.Pending && entry.TodoItem is null && !entry.IsTaskDeleted)
                {
                    await PopulateByPolicyAsync(entry, rule);
                    if (entry.State != ScheduleEntryState.Pending)
                    {
                        entry.UpdatedAt = now;
                        dirty = true;
                    }
                }
                else if (entry.State == ScheduleEntryState.Scheduled
                    && entry.TodoItem is { } genTask
                    && genTask.SourceRuleId == rid
                    && genTask.UpdatedAt < rule.UpdatedAt
                    && genTask.Steps.All(s => !s.IsCompleted))
                {
                    var normTags = TagUtil.Normalize(rule.Tags);
                    var tplTitles = rule.Steps.OrderBy(s => s.SortOrder).Select(s => s.Title).ToList();
                    var curTitles = genTask.Steps.OrderBy(s => s.SortOrder).Select(s => s.Title).ToList();

                    if (genTask.Title != rule.Title || genTask.Tags != normTags)
                    {
                        genTask.Title = rule.Title;
                        genTask.Tags = normTags;
                        genTask.UpdatedAt = now;
                        entry.TitleSnapshot = rule.Title;
                        entry.UpdatedAt = now;
                        dirty = true;
                    }

                    if (!curTitles.SequenceEqual(tplTitles))
                    {
                        _db.ScheduleEntrySteps.RemoveRange(entry.Steps);
                        _db.TodoSteps.RemoveRange(genTask.Steps);
                        entry.Steps.Clear();
                        genTask.Steps.Clear();

                        var order = 0;
                        foreach (var title in tplTitles)
                        {
                            var step = new TodoStep { UserId = Uid, Title = title, SortOrder = ++order };
                            genTask.Steps.Add(step);
                            entry.Steps.Add(new ScheduleEntryStep { TodoStep = step, SortOrder = order });
                        }

                        genTask.UpdatedAt = now;
                        entry.UpdatedAt = now;
                        dirty = true;
                    }
                }
            }
            else if (rule.Mode == ScheduleRuleMode.Pick
                && entry.State == ScheduleEntryState.Scheduled
                && entry.TodoItem is { } autoTask
                && autoTask.SourceRuleId == rid
                && autoTask.Steps.All(s => !s.IsCompleted))
            {
                await TaskLinkService.DetachLinkedStepsAsync(_db, Uid, autoTask.Id, now);
                _db.ScheduleEntrySteps.RemoveRange(entry.Steps);
                _db.TodoItems.Remove(autoTask);
                entry.Steps.Clear();
                entry.TodoItem = null;
                entry.TodoItemId = null;
                entry.TitleSnapshot = null;
                entry.IsTaskDeleted = false;
                entry.State = ScheduleEntryState.Pending;
                entry.UpdatedAt = now;
                dirty = true;
            }
        }

        var missing = rules.Where(r => existingEntries.All(e => e.RuleId != r.Id)).ToList();
        if (missing.Count == 0)
        {
            if (dirty) await _db.SaveChangesAsync();
            return;
        }

        foreach (var rule in missing)
        {
            var entry = new ScheduleEntry
            {
                UserId = Uid,
                Date = date,
                RuleId = rule.Id,
                StartTime = rule.StartTime,
                EndTime = rule.EndTime,
                CreatedAt = now,
                UpdatedAt = now,
            };

            if (rule.Mode == ScheduleRuleMode.Generate)
            {
                await PopulateByPolicyAsync(entry, rule);
            }
            else
            {
                entry.State = ScheduleEntryState.Pending;
            }

            _db.ScheduleEntries.Add(entry);
        }

        await _db.SaveChangesAsync();
    }

    private static void AttachExistingTaskToEntry(ScheduleEntry entry, TodoItem task, DateTime now)
    {
        entry.TodoItem = task;
        entry.TodoItemId = task.Id;
        entry.TitleSnapshot = task.Title;
        entry.IsTaskDeleted = false;
        entry.State = ScheduleEntryState.Scheduled;
        entry.UpdatedAt = now;

        entry.Steps.Clear();
        var order = 0;
        foreach (var step in task.Steps.Where(s => !s.IsCompleted).OrderBy(s => s.SortOrder))
        {
            entry.Steps.Add(new ScheduleEntryStep { TodoStepId = step.Id, SortOrder = ++order });
        }
    }

    private void PopulateGeneratedTask(ScheduleEntry entry, ScheduleRule rule, int sortOrder, DateTime now)
    {
        // 自动生成一张看板卡（带规则标签 + 步骤模板），再排进该时段
        var task = new TodoItem
        {
            UserId = Uid,
            Title = rule.Title,
            Tags = TagUtil.Normalize(rule.Tags),
            Status = TodoStatus.NotStarted,
            SourceRuleId = rule.Id,
            SortOrder = sortOrder,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var order = 0;
        foreach (var tpl in rule.Steps.OrderBy(s => s.SortOrder))
        {
            var step = new TodoStep { UserId = Uid, Title = tpl.Title, SortOrder = ++order };
            task.Steps.Add(step);
            entry.Steps.Add(new ScheduleEntryStep { TodoStep = step, SortOrder = order });
        }

        entry.TodoItem = task;
        entry.TitleSnapshot = task.Title;
        entry.State = ScheduleEntryState.Scheduled;
    }

    /// <summary>今天的条目是否「没动过」：没完成、没跳过、没勾过步骤、任务也还没开始。</summary>
    private static bool IsUntouched(ScheduleEntry entry)
    {
        if (entry.State is ScheduleEntryState.Completed or ScheduleEntryState.Skipped) return false;
        if (entry.Steps.Any(s => s.TodoStep?.IsCompleted == true)) return false;
        if (entry.TodoItem is { } task && task.Status != TodoStatus.NotStarted) return false;
        return true;
    }

    private IQueryable<ScheduleEntry> EntryQuery() => _db.ScheduleEntries
        .Include(e => e.Rule)
        .Include(e => e.TodoItem).ThenInclude(t => t!.Steps)
        .Include(e => e.Steps).ThenInclude(s => s.TodoStep);

    private async Task<TodayScheduleDto> BuildTodayAsync(DateOnly date, TimeZoneInfo tz, string tzId)
    {
        var entries = await EntryQuery()
            .Where(e => e.UserId == Uid && e.Date == date)
            .OrderBy(e => e.StartTime).ThenBy(e => e.Id)
            .ToListAsync();

        var now = DateTime.UtcNow;
        var reconciled = false;
        foreach (var e in entries)
        {
            if (RecomputeCompletion(e, now))
            {
                reconciled = true;
            }
        }
        if (reconciled)
        {
            await _db.SaveChangesAsync();
        }

        var unfinished = await EntryQuery()
            .Where(e => e.UserId == Uid && e.Date < date && e.HandledAt == null
                && (e.State == ScheduleEntryState.Pending || e.State == ScheduleEntryState.Scheduled))
            .OrderByDescending(e => e.Date).ThenBy(e => e.StartTime)
            .Take(50)
            .ToListAsync();

        var allLinkedIds = entries.Concat(unfinished)
            .SelectMany(e => e.Steps.Select(s => s.TodoStep?.LinkedTodoItemId)
                .Concat(e.TodoItem?.Steps.Select(s => s.LinkedTodoItemId) ?? []))
            .Where(id => id.HasValue)
            .Select(id => id!.Value);
        var linkedMap = await TaskLinkService.LoadLinkedTaskSummariesAsync(_db, Uid, allLinkedIds);

        var dto = new TodayScheduleDto
        {
            Date = date,
            TimeZoneId = tzId,
            Entries = entries.Select(e => ToEntryDto(e, tz, linkedMap)).ToList(),
            Unfinished = unfinished.Select(e => ToEntryDto(e, tz, linkedMap)).ToList(),
        };

        var nowTime = TimeOnly.FromDateTime(UserTime.ToUser(DateTime.UtcNow, tz));
        dto.NowTime = nowTime;
        dto.CurrentEntryId = dto.Entries.FirstOrDefault(e =>
            e.StartTime <= nowTime && nowTime < e.EndTime
            && (e.State == ScheduleEntryState.Pending || e.State == ScheduleEntryState.Scheduled))?.Id;

        return dto;
    }

    // ==================== 挑选模式 ====================

    public async Task<List<ScheduleCandidateDto>> GetCandidatesAsync(int entryId)
    {
        var entry = await _db.ScheduleEntries.Include(e => e.Rule)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid);
        if (entry is null) return [];

        // 规则的标签优先；临时安排没有规则，就用条目自己的标签
        var wanted = TagUtil.Split(entry.Rule?.Tags);
        if (wanted.Length == 0) wanted = TagUtil.Split(entry.Tags);

        var tasks = await _db.TodoItems.Include(t => t.Steps)
            .Where(t => t.UserId == Uid && !t.IsArchived
                && t.Status != TodoStatus.Done && t.Status != TodoStatus.Frozen)
            .ToListAsync();

        // 整标签精确匹配（在内存里做，避免 LIKE 把「工作」命中「工作A」）
        if (wanted.Length > 0)
        {
            tasks = tasks.Where(t => TagUtil.ContainsAny(t.Tags, wanted)).ToList();
        }

        var (tz, _) = await GetTzAsync();
        var now = DateTime.UtcNow;
        var linkedIds = tasks.SelectMany(t => t.Steps)
            .Where(s => s.LinkedTodoItemId.HasValue)
            .Select(s => s.LinkedTodoItemId!.Value);
        var linkedMap = await TaskLinkService.LoadLinkedTaskSummariesAsync(_db, Uid, linkedIds);

        return tasks
            .OrderByDescending(t => Score(t, now))
            .ThenBy(t => t.CreatedAt)
            .Select(t => new ScheduleCandidateDto
            {
                Id = t.Id,
                Title = t.Title,
                Tags = t.Tags,
                Priority = t.Priority,
                DueDate = UserTime.ToUser(t.DueDate, tz),
                Status = t.Status,
                Steps = t.Steps.OrderBy(s => s.SortOrder).Select(s =>
                {
                    LinkedTaskSummary? linked = null;
                    if (s.LinkedTodoItemId is { } lid) linkedMap.TryGetValue(lid, out linked);
                    return new TodoStepDto
                    {
                        Id = s.Id,
                        Title = s.Title,
                        IsCompleted = s.IsCompleted,
                        DueDate = UserTime.ToUser(s.DueDate, tz),
                        SortOrder = s.SortOrder,
                        LinkedTodoItemId = s.LinkedTodoItemId,
                        LinkedTaskTitle = linked?.Title,
                        LinkedTaskStatus = linked?.Status,
                        LinkedTaskDoneSteps = linked?.DoneSteps ?? 0,
                        LinkedTaskTotalSteps = linked?.TotalSteps ?? 0,
                        LinkedTaskIsArchived = linked?.IsArchived ?? false,
                    };
                }).ToList(),
            })
            .ToList();
    }

    public async Task<TodayScheduleDto?> PickAsync(int entryId, PickScheduleTaskRequest request)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);

        var entry = await _db.ScheduleEntries.Include(e => e.Rule).Include(e => e.Steps)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid);
        if (entry is null || entry.Date != today) return null;

        var task = await _db.TodoItems.Include(t => t.Steps)
            .FirstOrDefaultAsync(t => t.Id == request.TodoItemId && t.UserId == Uid);
        if (task is null || task.IsArchived
            || task.Status == TodoStatus.Done || task.Status == TodoStatus.Frozen)
        {
            return null;
        }

        var wanted = TagUtil.Split(entry.Rule?.Tags);
        if (wanted.Length == 0) wanted = TagUtil.Split(entry.Tags);
        if (wanted.Length > 0 && !TagUtil.ContainsAny(task.Tags, wanted)) return null;

        var now = DateTime.UtcNow;
        entry.TodoItemId = task.Id;
        entry.TodoItem = task;
        entry.TitleSnapshot = task.Title;
        entry.IsTaskDeleted = false;
        entry.State = ScheduleEntryState.Scheduled;
        entry.UpdatedAt = now;

        ApplyEntrySteps(entry, task, request.StepIds, emptyMeansAll: true);
        RecomputeCompletion(entry, now);

        await _db.SaveChangesAsync();
        return await BuildTodayAsync(today, tz, tzId);
    }

    public async Task<TodayScheduleDto?> SetStepsAsync(int entryId, SetEntryStepsRequest request)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);

        var entry = await _db.ScheduleEntries.Include(e => e.Steps)
            .Include(e => e.TodoItem).ThenInclude(t => t!.Steps)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid);
        if (entry?.TodoItem is not { } task || entry.Date != today) return null;

        ApplyEntrySteps(entry, task, request.StepIds, emptyMeansAll: false);
        entry.UpdatedAt = DateTime.UtcNow;
        RecomputeCompletion(entry, DateTime.UtcNow);

        await _db.SaveChangesAsync();
        return await BuildTodayAsync(today, tz, tzId);
    }

    /// <summary>
    /// 重设条目今天要做的子步骤。已完成过的步骤始终保留（它们代表已经做掉的工作量）。
    /// <paramref name="emptyMeansAll"/>：挑选任务时空列表表示「全部」；手动改今日步骤时表示「一个都不排」。
    /// </summary>
    private static void ApplyEntrySteps(ScheduleEntry entry, TodoItem task, List<int>? stepIds, bool emptyMeansAll)
    {
        var selectAll = emptyMeansAll && (stepIds is null || stepIds.Count == 0);
        entry.Steps.Clear();

        var order = 0;
        foreach (var step in task.Steps.OrderBy(s => s.SortOrder))
        {
            if (!step.IsCompleted && !selectAll && !(stepIds?.Contains(step.Id) ?? false)) continue;
            entry.Steps.Add(new ScheduleEntryStep
            {
                TodoStepId = step.Id,
                TodoStep = step,
                SortOrder = ++order,
            });
        }
    }

    /// <summary>今天排定的步骤全部完成 → 条目完成；反之退回「已排定」。返回状态是否发生变化。</summary>
    internal static bool RecomputeCompletion(ScheduleEntry entry, DateTime now)
    {
        if (entry.State is ScheduleEntryState.Skipped or ScheduleEntryState.Pending)
            return false;

        if (entry.Steps.Count > 0)
        {
            if (entry.Steps.All(s => s.TodoStep?.IsCompleted == true))
            {
                if (entry.State != ScheduleEntryState.Completed)
                {
                    entry.State = ScheduleEntryState.Completed;
                    entry.CompletedAt ??= now;
                    entry.UpdatedAt = now;
                    return true;
                }
            }
            else if (entry.State == ScheduleEntryState.Completed)
            {
                entry.State = ScheduleEntryState.Scheduled;
                entry.CompletedAt = null;
                entry.UpdatedAt = now;
                return true;
            }
        }
        else if (entry.TodoItem is { Steps.Count: 0 } task)
        {
            if (task.Status == TodoStatus.Done && entry.State != ScheduleEntryState.Completed)
            {
                entry.State = ScheduleEntryState.Completed;
                entry.CompletedAt ??= now;
                entry.UpdatedAt = now;
                return true;
            }
            if (task.Status != TodoStatus.Done && entry.State == ScheduleEntryState.Completed)
            {
                entry.State = ScheduleEntryState.Scheduled;
                entry.CompletedAt = null;
                entry.UpdatedAt = now;
                return true;
            }
        }
        else if (entry.TodoItem is { Steps.Count: > 0 } && entry.State == ScheduleEntryState.Completed)
        {
            entry.State = ScheduleEntryState.Scheduled;
            entry.CompletedAt = null;
            entry.UpdatedAt = now;
            return true;
        }

        return false;
    }

    /// <summary>同步今天指向同一任务的其他日程项的完成状态。</summary>
    private async Task SyncSiblingTodayEntriesAsync(DateOnly today, int todoItemId, int excludeEntryId, DateTime now)
    {
        var siblings = await _db.ScheduleEntries
            .Include(e => e.Steps).ThenInclude(s => s.TodoStep)
            .Include(e => e.TodoItem).ThenInclude(t => t!.Steps)
            .Where(e => e.UserId == Uid && e.Date == today && e.TodoItemId == todoItemId && e.Id != excludeEntryId)
            .ToListAsync();

        foreach (var sibling in siblings)
        {
            RecomputeCompletion(sibling, now);
        }
    }

    // ==================== 子步骤推进 ====================

    public async Task<TodayScheduleDto?> ToggleStepAsync(int entryId, int todoStepId)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);
        var now = DateTime.UtcNow;

        var entry = await _db.ScheduleEntries
            .Include(e => e.Steps).ThenInclude(s => s.TodoStep)
            .Include(e => e.TodoItem).ThenInclude(t => t!.Steps)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid);
        if (entry?.TodoItem is not { } task || entry.Date != today) return null;

        var step = entry.Steps.FirstOrDefault(s => s.TodoStepId == todoStepId)?.TodoStep;
        if (step is null) return null;

        if (step.LinkedTodoItemId.HasValue)
        {
            throw new InvalidOperationException("该子步骤已关联任务，请先完成关联任务");
        }

        var prevStatus = task.Status;
        step.IsCompleted = !step.IsCompleted;

        // 与看板一致：勾第一个步骤把任务从「未开始」推进到「进行中」
        if (task.Status == TodoStatus.NotStarted && task.Steps.Any(s => s.IsCompleted))
        {
            task.Status = TodoStatus.InProgress;
        }

        // 今天排定的步骤全部完成 → 日程项完成（同步今天同任务的其他日程项）
        RecomputeCompletion(entry, now);
        await SyncSiblingTodayEntriesAsync(today, task.Id, entry.Id, now);

        // 任务的全部子步骤完成 → 直接进「已完成」（跳过收敛中，不再弹确认）
        if (task.Steps.Count > 0 && task.Steps.All(s => s.IsCompleted))
        {
            task.Status = TodoStatus.Done;
            task.DoneAt ??= now;
        }
        else if (task.Status == TodoStatus.Done)
        {
            task.Status = TodoStatus.InProgress;
            task.DoneAt = null;
        }

        entry.UpdatedAt = now;
        task.UpdatedAt = now;
        await _db.SaveChangesAsync();
        if (task.Status != prevStatus)
        {
            await TaskLinkService.SyncAfterStatusChangeAsync(_db, Uid, task.Id, now, tz);
        }
        return await BuildTodayAsync(today, tz, tzId);
    }

    /// <summary>无子步骤的任务：直接切换该日程项的完成状态。</summary>
    public async Task<TodayScheduleDto?> CompleteEntryAsync(int entryId)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);
        var now = DateTime.UtcNow;

        var entry = await _db.ScheduleEntries
            .Include(e => e.TodoItem).ThenInclude(t => t!.Steps)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid);
        if (entry is null || entry.Date != today) return null;
        if (entry.TodoItem is { Steps.Count: > 0 }) return null; // 有子步骤请走 ToggleStepAsync

        var done = entry.State != ScheduleEntryState.Completed;
        entry.State = done ? ScheduleEntryState.Completed : ScheduleEntryState.Scheduled;
        entry.CompletedAt = done ? now : null;
        entry.UpdatedAt = now;

        int? changedTaskId = null;
        if (entry.TodoItem is { } task)
        {
            var prevStatus = task.Status;
            if (done)
            {
                task.Status = TodoStatus.Done;
                task.DoneAt ??= now;
            }
            else if (task.Status == TodoStatus.Done)
            {
                task.Status = TodoStatus.InProgress;
                task.DoneAt = null;
            }
            if (task.Status != prevStatus) changedTaskId = task.Id;
            task.UpdatedAt = now;
            await SyncSiblingTodayEntriesAsync(today, task.Id, entry.Id, now);
        }

        await _db.SaveChangesAsync();
        if (changedTaskId is { } tid)
        {
            await TaskLinkService.SyncAfterStatusChangeAsync(_db, Uid, tid, now, tz);
        }
        return await BuildTodayAsync(today, tz, tzId);
    }

    // ==================== 手动生成今日任务（Prompt 策略） ====================

    public async Task<TodayScheduleDto?> GenerateEntryTaskAsync(int entryId)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);
        var now = DateTime.UtcNow;

        var entry = await _db.ScheduleEntries
            .Include(e => e.Rule).ThenInclude(r => r!.Steps)
            .Include(e => e.Steps)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid && e.Date == today);

        if (entry is null || entry.State != ScheduleEntryState.Pending || entry.TodoItemId is not null)
            return null;
        if (entry.Rule is not { Mode: ScheduleRuleMode.Generate } rule)
            return null;

        var maxSort = await _db.TodoItems
            .Where(t => t.UserId == Uid && t.Status == TodoStatus.NotStarted)
            .Select(t => (int?)t.SortOrder).MaxAsync() ?? 0;

        PopulateGeneratedTask(entry, rule, maxSort + 1, now);
        entry.UpdatedAt = now;

        await _db.SaveChangesAsync();
        return await BuildTodayAsync(today, tz, tzId);
    }

    // ==================== 手动临时安排 ====================

    public async Task<TodayScheduleDto?> CreateManualEntryAsync(CreateManualEntryRequest request)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);
        if (request.EndTime <= request.StartTime) return null;

        var now = DateTime.UtcNow;
        var entry = new ScheduleEntry
        {
            UserId = Uid,
            Date = today,
            RuleId = null,
            StartTime = request.StartTime,
            EndTime = request.EndTime,
            Tags = TagUtil.Normalize(request.Tags),
            CreatedAt = now,
            UpdatedAt = now,
        };

        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            // 填了事项 → 直接建一张看板卡并排上（相当于「只此一次」的生成模式）
            var maxSort = await _db.TodoItems
                .Where(t => t.UserId == Uid && t.Status == TodoStatus.NotStarted)
                .Select(t => (int?)t.SortOrder).MaxAsync() ?? 0;

            var task = new TodoItem
            {
                UserId = Uid,
                Title = request.Title.Trim(),
                Tags = entry.Tags,
                Status = TodoStatus.NotStarted,
                SortOrder = maxSort + 1,
                CreatedAt = now,
                UpdatedAt = now,
            };

            entry.TodoItem = task;
            entry.TitleSnapshot = task.Title;
            entry.TaskCreatedHere = true;
            entry.State = ScheduleEntryState.Scheduled;
        }
        else
        {
            // 没填事项 → 落成「待选」，稍后在今日面板里挑一个
            entry.State = ScheduleEntryState.Pending;
        }

        _db.ScheduleEntries.Add(entry);
        await _db.SaveChangesAsync();
        return await BuildTodayAsync(today, tz, tzId);
    }

    /// <summary>编辑一条临时安排（只允许今天的、且不属于任何规则的条目）。</summary>
    public async Task<TodayScheduleDto?> UpdateManualEntryAsync(int entryId, CreateManualEntryRequest request)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);
        if (request.EndTime <= request.StartTime) return null;

        var entry = await _db.ScheduleEntries
            .Include(e => e.TodoItem).ThenInclude(t => t!.Steps)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid);
        if (entry is null || entry.RuleId is not null || entry.Date != today) return null;

        var now = DateTime.UtcNow;
        entry.StartTime = request.StartTime;
        entry.EndTime = request.EndTime;
        entry.Tags = TagUtil.Normalize(request.Tags);
        entry.UpdatedAt = now;

        var title = request.Title?.Trim();
        if (!string.IsNullOrWhiteSpace(title))
        {
            if (entry.TodoItem is { } linked)
            {
                // 已经有卡了：改标题就是改这张卡
                linked.Title = title;
                linked.Tags = entry.Tags;
                linked.UpdatedAt = now;
                entry.TitleSnapshot = title;
            }
            else
            {
                // 原来只是「待选」，现在补了事项 → 建卡并排上
                var maxSort = await _db.TodoItems
                    .Where(t => t.UserId == Uid && t.Status == TodoStatus.NotStarted)
                    .Select(t => (int?)t.SortOrder).MaxAsync() ?? 0;

                var task = new TodoItem
                {
                    UserId = Uid,
                    Title = title,
                    Tags = entry.Tags,
                    Status = TodoStatus.NotStarted,
                    SortOrder = maxSort + 1,
                    CreatedAt = now,
                    UpdatedAt = now,
                };

                entry.TodoItem = task;
                entry.TitleSnapshot = title;
                entry.TaskCreatedHere = true;
                entry.State = ScheduleEntryState.Scheduled;
            }
        }

        await _db.SaveChangesAsync();
        return await BuildTodayAsync(today, tz, tzId);
    }

    /// <summary>
    /// 删除一条临时安排。
    /// 只删「本条安排自动建的」任务；从看板挑进来的只解除关联、卡片留在看板。
    /// </summary>
    public async Task<TodayScheduleDto?> DeleteManualEntryAsync(int entryId)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);

        var entry = await _db.ScheduleEntries
            .Include(e => e.TodoItem)
            .Include(e => e.Steps)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid);
        if (entry is null || entry.RuleId is not null || entry.Date != today) return null;

        if (entry.TaskCreatedHere && entry.TodoItem is { } task)
        {
            await TaskLinkService.DetachLinkedStepsAsync(_db, Uid, task.Id, DateTime.UtcNow);
            _db.TodoItems.Remove(task);
        }

        _db.ScheduleEntries.Remove(entry);
        await _db.SaveChangesAsync();
        return await BuildTodayAsync(today, tz, tzId);
    }

    // ==================== 跳过今天 ====================

    public async Task<TodayScheduleDto?> SkipTodayAsync(int ruleId)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);
        var now = DateTime.UtcNow;

        var rule = await _db.ScheduleRules.FirstOrDefaultAsync(r => r.Id == ruleId && r.UserId == Uid);
        if (rule is null) return null;

        var entry = await _db.ScheduleEntries
            .Include(e => e.TodoItem).ThenInclude(t => t!.Steps)
            .FirstOrDefaultAsync(e => e.UserId == Uid && e.Date == today && e.RuleId == ruleId);

        if (entry is null)
        {
            _db.ScheduleEntries.Add(new ScheduleEntry
            {
                UserId = Uid,
                Date = today,
                RuleId = ruleId,
                StartTime = rule.StartTime,
                EndTime = rule.EndTime,
                State = ScheduleEntryState.Skipped,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        else
        {
            // 生成模式下已建卡且一点没动 → 撤掉这张卡，才真正是「不产生任务」
            if (entry.TodoItem is { } task
                && task.SourceRuleId == ruleId
                && task.Status == TodoStatus.NotStarted
                && task.Steps.All(s => !s.IsCompleted))
            {
                await TaskLinkService.DetachLinkedStepsAsync(_db, Uid, task.Id, now);
                _db.TodoItems.Remove(task);
                entry.TodoItem = null;
                entry.TodoItemId = null;
                entry.TitleSnapshot = null;
                entry.IsTaskDeleted = false;
            }

            entry.State = ScheduleEntryState.Skipped;
            entry.UpdatedAt = now;
        }

        await _db.SaveChangesAsync();
        return await BuildTodayAsync(today, tz, tzId);
    }

    // ==================== 昨日未完成的处置 ====================

    public async Task<TodayScheduleDto?> CarryOverAsync(int entryId)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);
        var now = DateTime.UtcNow;

        var old = await _db.ScheduleEntries.Include(e => e.Steps).ThenInclude(s => s.TodoStep)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid);
        if (old is null || old.Date >= today) return null;
        if (old.HandledAt is not null) return await BuildTodayAsync(today, tz, tzId);

        ScheduleEntry target;
        var sameRuleToday = old.RuleId is { } rid
            ? await _db.ScheduleEntries
                .Include(e => e.Steps).ThenInclude(s => s.TodoStep)
                .Include(e => e.TodoItem).ThenInclude(t => t!.Steps)
                .FirstOrDefaultAsync(e => e.UserId == Uid && e.Date == today && e.RuleId == rid)
            : null;

        if (sameRuleToday is not null && sameRuleToday.State == ScheduleEntryState.Pending)
        {
            target = sameRuleToday;
        }
        else if (sameRuleToday is not null
            && IsUntouched(sameRuleToday)
            && sameRuleToday.TodoItem is { } todayAutoTask
            && todayAutoTask.SourceRuleId == old.RuleId
            && todayAutoTask.Id != old.TodoItemId)
        {
            // 今天这条规则自动建的新卡还没动过：撤掉它再换入昨天的旧卡，避免在看板留下孤儿卡
            await TaskLinkService.DetachLinkedStepsAsync(_db, Uid, todayAutoTask.Id, now);
            _db.TodoItems.Remove(todayAutoTask);
            sameRuleToday.TodoItem = null;
            sameRuleToday.TodoItemId = null;
            target = sameRuleToday;
        }
        else
        {
            target = new ScheduleEntry
            {
                UserId = Uid,
                Date = today,
                StartTime = old.StartTime,
                EndTime = old.EndTime,
                CreatedAt = now,
                UpdatedAt = now,
            };

            // 借用规则位（若今天该规则的位还空着），这样它在今日视图里仍显示规则名
            if (old.RuleId is { } ruleId && sameRuleToday is null)
            {
                target.RuleId = ruleId;
            }

            _db.ScheduleEntries.Add(target);
        }

        target.TodoItemId = old.TodoItemId;
        target.TitleSnapshot = old.TitleSnapshot;
        target.IsTaskDeleted = old.IsTaskDeleted;
        target.State = old.TodoItemId is null ? ScheduleEntryState.Pending : ScheduleEntryState.Scheduled;
        target.UpdatedAt = now;

        // 只把还没做完的步骤带过来
        target.Steps.Clear();
        var order = 0;
        foreach (var s in old.Steps.Where(s => s.TodoStep?.IsCompleted != true).OrderBy(s => s.SortOrder))
        {
            target.Steps.Add(new ScheduleEntryStep { TodoStepId = s.TodoStepId, SortOrder = ++order });
        }

        old.HandledAt = now;
        old.UpdatedAt = now;

        await _db.SaveChangesAsync();
        return await BuildTodayAsync(today, tz, tzId);
    }

    public async Task<TodayScheduleDto?> IgnoreUnfinishedAsync(int entryId)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);
        var now = DateTime.UtcNow;

        var entry = await _db.ScheduleEntries
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid);
        if (entry is null || entry.Date >= today) return null;
        if (entry.HandledAt is not null) return await BuildTodayAsync(today, tz, tzId);
        if (entry.State is not (ScheduleEntryState.Pending or ScheduleEntryState.Scheduled)) return null;

        // 只收起提醒：保留关联任务、步骤、状态以及历史统计口径。
        entry.HandledAt = now;
        entry.UpdatedAt = now;

        if (entry.RuleId is { } rid)
        {
            await TryMaterializePendingPromptTodayAsync(rid, entry.Id, today, now);
        }

        await _db.SaveChangesAsync();
        return await BuildTodayAsync(today, tz, tzId);
    }

    public async Task<TodayScheduleDto?> FreezeEntryTaskAsync(int entryId)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);
        var now = DateTime.UtcNow;

        var entry = await _db.ScheduleEntries.Include(e => e.TodoItem)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid);
        if (entry is null) return null;

        int? frozenTaskId = null;
        if (entry.TodoItem is { } task)
        {
            var prevStatus = task.Status;
            task.PreviousStatus = task.Status;
            task.FrozenReason = "日程未完成";
            task.FrozeAt = now;
            task.Status = TodoStatus.Frozen;
            task.UpdatedAt = now;
            if (prevStatus != TodoStatus.Frozen) frozenTaskId = task.Id;
        }

        entry.HandledAt = now;
        entry.UpdatedAt = now;

        if (entry.RuleId is { } rid)
        {
            await TryMaterializePendingPromptTodayAsync(rid, entry.Id, today, now);
        }

        await _db.SaveChangesAsync();
        if (frozenTaskId is { } tid)
        {
            await TaskLinkService.SyncAfterStatusChangeAsync(_db, Uid, tid, now, tz);
        }
        return await BuildTodayAsync(today, tz, tzId);
    }

    public async Task<TodayScheduleDto?> DeleteEntryTaskAsync(int entryId)
    {
        var (tz, tzId) = await GetTzAsync();
        var today = UserTime.Today(tz);
        var now = DateTime.UtcNow;

        var entry = await _db.ScheduleEntries.Include(e => e.TodoItem)
            .FirstOrDefaultAsync(e => e.Id == entryId && e.UserId == Uid);
        if (entry is null) return null;

        if (entry.TodoItem is { } task)
        {
            await TaskLinkService.DetachLinkedStepsAsync(_db, Uid, task.Id, now);
            entry.TitleSnapshot = task.Title;
            entry.IsTaskDeleted = true;
            entry.TodoItem = null;
            entry.TodoItemId = null;
            _db.TodoItems.Remove(task);
        }

        entry.HandledAt = now;
        entry.UpdatedAt = now;

        if (entry.RuleId is { } rid)
        {
            await TryMaterializePendingPromptTodayAsync(rid, entry.Id, today, now);
        }

        await _db.SaveChangesAsync();
        return await BuildTodayAsync(today, tz, tzId);
    }

    /// <summary>
    /// 在「手动确认」策略下，用户把过往未完成项冻结/删除后，如果该规则已无其它未处理的过往条目，
    /// 则立即为今日处于待定状态的同规则条目生成新任务。
    /// </summary>
    private async Task TryMaterializePendingPromptTodayAsync(int ruleId, int handledEntryId, DateOnly today, DateTime now)
    {
        var todayEntry = await _db.ScheduleEntries
            .Include(e => e.Rule).ThenInclude(r => r!.Steps)
            .Include(e => e.Steps)
            .FirstOrDefaultAsync(e => e.UserId == Uid
                && e.Date == today
                && e.RuleId == ruleId
                && e.State == ScheduleEntryState.Pending
                && e.TodoItemId == null);
        if (todayEntry?.Rule is not { Mode: ScheduleRuleMode.Generate, UnfinishedPolicy: ScheduleUnfinishedPolicy.Prompt } rule)
            return;

        var hasOtherUnhandled = await _db.ScheduleEntries
            .AnyAsync(e => e.UserId == Uid
                && e.Id != handledEntryId
                && e.Date < today
                && e.RuleId == ruleId
                && e.HandledAt == null
                && (e.State == ScheduleEntryState.Pending || e.State == ScheduleEntryState.Scheduled));
        if (hasOtherUnhandled) return;

        var maxSort = await _db.TodoItems
            .Where(t => t.UserId == Uid && t.Status == TodoStatus.NotStarted)
            .Select(t => (int?)t.SortOrder).MaxAsync() ?? 0;

        PopulateGeneratedTask(todayEntry, rule, maxSort + 1, now);
        todayEntry.UpdatedAt = now;
    }

    // ==================== 历史 ====================

    public async Task<List<ScheduleHistoryDto>> GetHistoryAsync(DateOnly from, DateOnly to, int? ruleId = null)
    {
        var (tz, _) = await GetTzAsync();

        var query = EntryQuery().Where(e => e.UserId == Uid && e.Date >= from && e.Date <= to);
        if (ruleId is { } rid) query = query.Where(e => e.RuleId == rid);

        var entries = await query
            .OrderByDescending(e => e.Date).ThenBy(e => e.StartTime)
            .ToListAsync();

        var linkedIds = entries
            .SelectMany(e => e.Steps.Select(s => s.TodoStep?.LinkedTodoItemId)
                .Concat(e.TodoItem?.Steps.Select(s => s.LinkedTodoItemId) ?? []))
            .Where(id => id.HasValue)
            .Select(id => id!.Value);
        var linkedMap = await TaskLinkService.LoadLinkedTaskSummariesAsync(_db, Uid, linkedIds);

        return entries
            .GroupBy(e => e.Date)
            .Select(g => new ScheduleHistoryDto
            {
                Date = g.Key,
                Entries = g.Select(e => ToEntryDto(e, tz, linkedMap)).ToList(),
            })
            .ToList();
    }

    // ==================== 统计 ====================

    public async Task<ScheduleStatsDto> GetStatsAsync()
    {
        var (tz, _) = await GetTzAsync();
        var today = UserTime.Today(tz);

        var start30 = today.AddDays(-29);
        var startPrev30 = today.AddDays(-59);
        var daysSinceMonday = ((int)today.DayOfWeek + 6) % 7; // 周一为一周开始
        var thisMonday = today.AddDays(-daysSinceMonday);
        var flowStart = thisMonday.AddDays(-7 * 7);

        var windowStart = flowStart < startPrev30 ? flowStart : startPrev30;

        var rows = await _db.ScheduleEntries
            .Where(e => e.UserId == Uid && e.Date >= windowStart && e.Date <= today)
            .Select(e => new { e.Date, e.State, e.StartTime, e.EndTime, e.RuleId })
            .ToListAsync();

        static bool IsDone(ScheduleEntryState s) => s == ScheduleEntryState.Completed;
        static bool IsCounted(ScheduleEntryState s) => s != ScheduleEntryState.Skipped;

        var dto = new ScheduleStatsDto();

        var todayRows = rows.Where(r => r.Date == today).ToList();
        dto.TodayDone = todayRows.Count(r => IsDone(r.State));
        dto.TodayPlanned = todayRows.Count(r => IsCounted(r.State));

        var last30 = rows.Where(r => r.Date >= start30).ToList();
        var prev30 = rows.Where(r => r.Date >= startPrev30 && r.Date < start30).ToList();
        dto.Last30Done = last30.Count(r => IsDone(r.State));
        dto.Last30Planned = last30.Count(r => IsCounted(r.State));
        dto.Prev30Done = prev30.Count(r => IsDone(r.State));
        dto.Prev30Planned = prev30.Count(r => IsCounted(r.State));

        // --- 近 8 周排定 / 完成 ---
        for (var i = 7; i >= 0; i--)
        {
            var weekStart = thisMonday.AddDays(-7 * i);
            var weekEnd = weekStart.AddDays(7);
            var weekRows = rows.Where(r => r.Date >= weekStart && r.Date < weekEnd).ToList();
            dto.WeeklyExecution.Add(new WeeklyExecutionDto
            {
                WeekLabel = weekStart.ToString("MM/dd"),
                IsCurrent = i == 0,
                Planned = weekRows.Count(r => IsCounted(r.State)),
                Done = weekRows.Count(r => IsDone(r.State)),
            });
        }

        // --- 日均排期（近30天，按「有安排的天数」平均） ---
        var scheduled = last30.Where(r => IsCounted(r.State)).ToList();
        var scheduledDays = scheduled.Select(r => r.Date).Distinct().Count();
        dto.AvgDailyMinutes = scheduledDays == 0
            ? 0
            : (int)Math.Round(scheduled.Sum(r => (r.EndTime - r.StartTime).TotalMinutes) / scheduledDays);

        // --- 连续全勤：从昨天往前数；有安排且当天全部完成才算一天，没安排的日子跳过不打断 ---
        var byDate = rows.GroupBy(r => r.Date).ToDictionary(g => g.Key, g => g.ToList());
        var streak = 0;
        for (var d = today.AddDays(-1); d >= today.AddDays(-400); d = d.AddDays(-1))
        {
            if (!byDate.TryGetValue(d, out var dayRows)) continue;
            var counted = dayRows.Where(r => IsCounted(r.State)).ToList();
            if (counted.Count == 0) continue;
            if (counted.All(r => IsDone(r.State))) streak++;
            else break;
        }
        dto.StreakDays = streak;

        // --- 规则执行榜（近30天，只列真的排过的规则） ---
        var ruleIds = last30.Where(r => r.RuleId != null).Select(r => r.RuleId!.Value).Distinct().ToList();
        if (ruleIds.Count > 0)
        {
            var ruleInfos = await _db.ScheduleRules
                .Where(r => r.UserId == Uid && ruleIds.Contains(r.Id))
                .Select(r => new { r.Id, r.Title, r.Mode, r.StartTime, r.EndTime })
                .ToListAsync();

            dto.Rules = ruleIds
                .Select(id =>
                {
                    var info = ruleInfos.FirstOrDefault(x => x.Id == id);
                    var group = last30.Where(r => r.RuleId == id).ToList();
                    return new RulePerformanceDto
                    {
                        RuleId = id,
                        Title = info?.Title ?? "已删除的规则",
                        Mode = info?.Mode ?? ScheduleRuleMode.Pick,
                        TimeLabel = info is null ? string.Empty : $"{info.StartTime:HH\\:mm}–{info.EndTime:HH\\:mm}",
                        Planned = group.Count(r => IsCounted(r.State)),
                        Done = group.Count(r => IsDone(r.State)),
                        Skipped = group.Count(r => r.State == ScheduleEntryState.Skipped),
                    };
                })
                .OrderByDescending(r => r.Planned)
                .ThenBy(r => r.Rate)
                .ToList();
        }

        // --- 一条可行动的建议 ---
        var worst = dto.Rules.Where(r => r.Planned >= 5).OrderBy(r => r.Rate).ThenByDescending(r => r.Skipped).FirstOrDefault();
        if (worst is not null && worst.Rate < 80)
        {
            dto.Insight = $"「{worst.Title}」{worst.TimeLabel} 近 30 天排定 {worst.Planned} 次、完成率 {worst.Rate}%"
                + (worst.Skipped > 0 ? $"，其中跳过 {worst.Skipped} 次" : "")
                + " —— 考虑换个时段，或改成挑选模式。";
        }
        else
        {
            var skipHeavy = dto.Rules.Where(r => r.Skipped >= 3).OrderByDescending(r => r.Skipped).FirstOrDefault();
            if (skipHeavy is not null)
            {
                dto.Insight = $"「{skipHeavy.Title}」{skipHeavy.TimeLabel} 近 30 天跳过了 {skipHeavy.Skipped} 次 —— 这个时段可能排得不合适。";
            }
            else if (dto.Last30Planned >= 5 && dto.Last30Rate >= 80)
            {
                dto.Insight = $"近 30 天日程完成率 {dto.Last30Rate}%，排得住，保持。";
            }
        }

        return dto;
    }

    // ==================== 映射与工具 ====================

    private static ScheduleRuleDto ToRuleDto(ScheduleRule r) => new()
    {
        Id = r.Id,
        Title = r.Title,
        Mode = r.Mode,
        UnfinishedPolicy = r.UnfinishedPolicy,
        DaysOfWeek = r.DaysOfWeek,
        StartTime = r.StartTime,
        EndTime = r.EndTime,
        Tags = r.Tags,
        IsActive = r.IsActive,
        StartDate = r.StartDate,
        EndDate = r.EndDate,
        SortOrder = r.SortOrder,
        Steps = r.Steps.OrderBy(s => s.SortOrder)
            .Select(s => new ScheduleRuleStepDto { Id = s.Id, Title = s.Title, SortOrder = s.SortOrder })
            .ToList(),
    };

    private static ScheduleEntryDto ToEntryDto(ScheduleEntry e, TimeZoneInfo tz, Dictionary<int, LinkedTaskSummary> linkedMap) => new()
    {
        Id = e.Id,
        Date = e.Date,
        RuleId = e.RuleId,
        RuleTitle = e.Rule?.Title ?? (e.RuleId is null ? "临时安排" : "已删除的规则"),
        RuleMode = e.Rule?.Mode,
        RuleUnfinishedPolicy = e.Rule?.UnfinishedPolicy,
        TodoItemId = e.TodoItemId,
        // 没有任务时不要显示「任务已删除」——待选就用规则名/临时安排占位
        Title = e.TodoItem?.Title
                ?? e.TitleSnapshot
                ?? (e.Rule is not null ? e.Rule.Title : "临时安排"),
        Tags = e.TodoItem?.Tags ?? e.Tags,
        TodoStatus = e.TodoItem?.Status,
        StartTime = e.StartTime,
        EndTime = e.EndTime,
        State = e.State,
        IsTaskDeleted = e.IsTaskDeleted,
        TaskCreatedHere = e.TaskCreatedHere,
        CompletedAt = UserTime.ToUser(e.CompletedAt, tz),
        Steps = e.Steps.OrderBy(s => s.SortOrder).Select(s =>
        {
            LinkedTaskSummary? linked = null;
            if (s.TodoStep?.LinkedTodoItemId is { } lid) linkedMap.TryGetValue(lid, out linked);
            return new ScheduleEntryStepDto
            {
                Id = s.Id,
                TodoStepId = s.TodoStepId,
                Title = s.TodoStep?.Title ?? string.Empty,
                IsCompleted = s.TodoStep?.IsCompleted ?? false,
                SortOrder = s.SortOrder,
                LinkedTodoItemId = s.TodoStep?.LinkedTodoItemId,
                LinkedTaskTitle = linked?.Title,
                LinkedTaskStatus = linked?.Status,
                LinkedTaskDoneSteps = linked?.DoneSteps ?? 0,
                LinkedTaskTotalSteps = linked?.TotalSteps ?? 0,
            };
        }).ToList(),
        TaskSteps = e.TodoItem is null
            ? new List<TodoStepDto>()
            : e.TodoItem.Steps.OrderBy(s => s.SortOrder).Select(s =>
            {
                LinkedTaskSummary? linked = null;
                if (s.LinkedTodoItemId is { } lid) linkedMap.TryGetValue(lid, out linked);
                return new TodoStepDto
                {
                    Id = s.Id,
                    Title = s.Title,
                    IsCompleted = s.IsCompleted,
                    DueDate = UserTime.ToUser(s.DueDate, tz),
                    SortOrder = s.SortOrder,
                    LinkedTodoItemId = s.LinkedTodoItemId,
                    LinkedTaskTitle = linked?.Title,
                    LinkedTaskStatus = linked?.Status,
                    LinkedTaskDoneSteps = linked?.DoneSteps ?? 0,
                    LinkedTaskTotalSteps = linked?.TotalSteps ?? 0,
                    LinkedTaskIsArchived = linked?.IsArchived ?? false,
                };
            }).ToList(),
    };

    private static double Weight(int priority) => priority switch
    {
        1 => 1,
        2 => 2,
        3 => 4,
        4 => 8,
        _ => 0,
    };

    private static double Score(TodoItem t, DateTime now)
    {
        if (t.DueDate is not { } due) return 0;
        var hours = Math.Max((due - now).TotalHours, 1);
        return Weight(t.Priority) * (1.0 / hours);
    }
}
