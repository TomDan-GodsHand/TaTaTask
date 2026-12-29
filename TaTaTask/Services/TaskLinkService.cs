using Microsoft.EntityFrameworkCore;
using TaTaTask.Data;
using TaTaTask.Models.Dtos;
using TaTaTask.Models.Entities;
using TaTaTask.Models.Enums;

namespace TaTaTask.Services;

internal sealed record LinkedTaskSummary(
    int Id,
    string Title,
    TodoStatus Status,
    bool IsArchived,
    int DoneSteps,
    int TotalSteps);

internal sealed class TaskLinkContext
{
    public static readonly TaskLinkContext Empty = new();

    public Dictionary<int, LinkedTaskSummary> LinkedTasks { get; init; } = new();
    public Dictionary<int, List<TodoLinkRefDto>> ReferencedBy { get; init; } = new();
}

/// <summary>
/// 子步骤 ↔ 独立任务 关联逻辑：批量摘要加载、DAG 判环、完成/撤回状态传播、删除解绑。
/// </summary>
internal static class TaskLinkService
{
    public static async Task<TaskLinkContext> LoadContextAsync(
        AppDbContext db,
        int userId,
        IReadOnlyCollection<TodoItem> items,
        CancellationToken ct = default)
    {
        if (items.Count == 0) return TaskLinkContext.Empty;

        var itemIds = items.Select(i => i.Id).Distinct().ToList();
        var linkedIds = items
            .SelectMany(i => i.Steps)
            .Where(s => s.LinkedTodoItemId.HasValue)
            .Select(s => s.LinkedTodoItemId!.Value)
            .Distinct()
            .ToList();

        var linkedTasks = await LoadLinkedTaskSummariesAsync(db, userId, linkedIds, ct);

        var refRows = await db.TodoSteps.AsNoTracking()
            .Where(s => s.UserId == userId
                && s.LinkedTodoItemId != null
                && itemIds.Contains(s.LinkedTodoItemId.Value)
                && s.TodoItem != null)
            .OrderBy(s => s.TodoItemId).ThenBy(s => s.SortOrder)
            .Select(s => new
            {
                TargetId = s.LinkedTodoItemId!.Value,
                Ref = new TodoLinkRefDto
                {
                    TodoItemId = s.TodoItemId,
                    Title = s.TodoItem!.Title,
                    Status = s.TodoItem.Status,
                    IsArchived = s.TodoItem.IsArchived,
                    StepId = s.Id,
                    StepTitle = s.Title,
                },
            })
            .ToListAsync(ct);

        var referencedBy = refRows
            .GroupBy(r => r.TargetId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Ref).ToList());

        return new TaskLinkContext
        {
            LinkedTasks = linkedTasks,
            ReferencedBy = referencedBy,
        };
    }

    public static async Task<Dictionary<int, LinkedTaskSummary>> LoadLinkedTaskSummariesAsync(
        AppDbContext db,
        int userId,
        IEnumerable<int> linkedTaskIds,
        CancellationToken ct = default)
    {
        var ids = linkedTaskIds.Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<int, LinkedTaskSummary>();

        var rows = await db.TodoItems.AsNoTracking()
            .Where(t => t.UserId == userId && ids.Contains(t.Id))
            .Select(t => new LinkedTaskSummary(
                t.Id,
                t.Title,
                t.Status,
                t.IsArchived,
                t.Steps.Count(s => s.IsCompleted),
                t.Steps.Count))
            .ToListAsync(ct);

        return rows.ToDictionary(r => r.Id);
    }

    /// <summary>
    /// 检查把 <paramref name="parentTaskId"/> 的某一步关联到 <paramref name="targetTaskId"/>
    /// 是否会形成自关联或有向环。
    /// </summary>
    public static async Task<bool> WouldCreateCycleAsync(
        AppDbContext db,
        int userId,
        int parentTaskId,
        int targetTaskId,
        CancellationToken ct = default)
    {
        if (parentTaskId == targetTaskId) return true;

        var edges = await db.TodoSteps.AsNoTracking()
            .Where(s => s.UserId == userId && s.LinkedTodoItemId != null)
            .Select(s => new { ParentId = s.TodoItemId, ChildId = s.LinkedTodoItemId!.Value })
            .ToListAsync(ct);

        var adj = new Dictionary<int, List<int>>();
        foreach (var e in edges)
        {
            if (!adj.TryGetValue(e.ParentId, out var list))
            {
                list = new List<int>();
                adj[e.ParentId] = list;
            }
            list.Add(e.ChildId);
        }

        var visited = new HashSet<int> { targetTaskId };
        var queue = new Queue<int>();
        queue.Enqueue(targetTaskId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!adj.TryGetValue(current, out var children)) continue;

            foreach (var next in children)
            {
                if (next == parentTaskId) return true;
                if (visited.Add(next)) queue.Enqueue(next);
            }
        }

        return false;
    }

    /// <summary>
    /// 当任务 <paramref name="changedTaskId"/> 的状态发生变化并已保存到数据库后，
    /// 同步所有引用它的未归档父任务步骤状态，并沿 DAG 向上传播撤回（Done → InProgress），
    /// 最后刷新受影响父任务在今日日程中的完成状态。
    /// </summary>
    public static async Task SyncAfterStatusChangeAsync(
        AppDbContext db,
        int userId,
        int changedTaskId,
        DateTime now,
        TimeZoneInfo tz,
        CancellationToken ct = default)
    {
        var initialStatus = await db.TodoItems
            .Where(t => t.Id == changedTaskId && t.UserId == userId)
            .Select(t => (TodoStatus?)t.Status)
            .FirstOrDefaultAsync(ct);
        if (initialStatus is null) return;

        var statusByTaskId = new Dictionary<int, TodoStatus> { [changedTaskId] = initialStatus.Value };
        var queued = new HashSet<int> { changedTaskId };
        var queue = new Queue<int>();
        queue.Enqueue(changedTaskId);

        var affectedParentIds = new HashSet<int>();
        var dirty = false;

        while (queue.Count > 0)
        {
            var currentId = queue.Dequeue();
            var isDone = statusByTaskId[currentId] == TodoStatus.Done;

            var referencingSteps = await db.TodoSteps
                .Include(s => s.TodoItem)
                .Where(s => s.UserId == userId && s.LinkedTodoItemId == currentId)
                .ToListAsync(ct);

            foreach (var step in referencingSteps)
            {
                var parent = step.TodoItem;
                if (parent is null || parent.IsArchived) continue;

                var parentChanged = false;
                if (step.IsCompleted != isDone)
                {
                    step.IsCompleted = isDone;
                    parentChanged = true;
                }

                if (isDone && parent.Status == TodoStatus.NotStarted)
                {
                    parent.Status = TodoStatus.InProgress;
                    parentChanged = true;
                }
                else if (!isDone && parent.Status == TodoStatus.Done)
                {
                    parent.Status = TodoStatus.InProgress;
                    parent.DoneAt = null;
                    parentChanged = true;

                    statusByTaskId[parent.Id] = parent.Status;
                    if (queued.Add(parent.Id)) queue.Enqueue(parent.Id);
                }

                if (parentChanged)
                {
                    parent.UpdatedAt = now;
                    affectedParentIds.Add(parent.Id);
                    dirty = true;
                }
            }
        }

        if (dirty)
        {
            await db.SaveChangesAsync(ct);
        }

        if (affectedParentIds.Count == 0) return;

        var today = UserTime.Today(tz);
        var entries = await db.ScheduleEntries
            .Include(e => e.Steps).ThenInclude(s => s.TodoStep)
            .Include(e => e.TodoItem).ThenInclude(t => t!.Steps)
            .Where(e => e.UserId == userId
                && e.Date == today
                && e.TodoItemId != null
                && affectedParentIds.Contains(e.TodoItemId.Value))
            .ToListAsync(ct);

        var scheduleDirty = false;
        foreach (var entry in entries)
        {
            if (ServerScheduleService.RecomputeCompletion(entry, now))
            {
                scheduleDirty = true;
            }
        }
        if (scheduleDirty)
        {
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// 任务被硬删除前解绑所有引用它的步骤：保留步骤标题和当时的完成状态，平滑退化为普通步骤。
    /// </summary>
    public static async Task DetachLinkedStepsAsync(
        AppDbContext db,
        int userId,
        int deletedTaskId,
        DateTime now,
        CancellationToken ct = default)
    {
        var steps = await db.TodoSteps
            .Include(s => s.TodoItem)
            .Where(s => s.UserId == userId && s.LinkedTodoItemId == deletedTaskId)
            .ToListAsync(ct);
        if (steps.Count == 0) return;

        foreach (var step in steps)
        {
            step.LinkedTodoItemId = null;
            step.LinkedTodoItem = null;
            if (step.TodoItem is not null)
            {
                step.TodoItem.UpdatedAt = now;
            }
        }
    }
}
