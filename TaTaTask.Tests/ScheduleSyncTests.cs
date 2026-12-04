using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaTaTask.Data;
using TaTaTask.Models.Dtos;
using TaTaTask.Models.Entities;
using TaTaTask.Models.Enums;
using TaTaTask.Services;
using Xunit;

namespace TaTaTask.Tests;

public sealed class ScheduleSyncTests
{
    private sealed class FakeCurrentUser(int userId) : ICurrentUser
    {
        public int? UserId { get; } = userId;
        public string? Username => "schedule-tester";
        public bool IsAuthenticated => true;
        public bool IsAdmin => false;
    }

    private static async Task<(SqliteConnection Conn, AppDbContext Db, ServerScheduleService Schedule, ServerTodoService Todo)> CreateContextAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(conn)
            .Options;
        var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var user = new User { Username = "schedule-tester", PasswordHash = "unused", TimeZoneId = "Asia/Shanghai" };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var current = new FakeCurrentUser(user.Id);
        return (conn, db, new ServerScheduleService(db, current), new ServerTodoService(db, current));
    }

    [Fact]
    public async Task ToggleStep_syncs_all_today_entries_sharing_same_task_and_step()
    {
        var (conn, db, schedule, todo) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var task = await todo.CreateAsync(new CreateTodoRequest
        {
            Title = "共享步骤任务",
            Steps = ["步骤一"],
        });
        var stepId = task.Steps[0].Id;

        var today = await schedule.CreateManualEntryAsync(new CreateManualEntryRequest
        {
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(10, 0),
        });
        today = await schedule.CreateManualEntryAsync(new CreateManualEntryRequest
        {
            StartTime = new TimeOnly(14, 0),
            EndTime = new TimeOnly(15, 0),
        });

        Assert.NotNull(today);
        var entry1Id = today!.Entries[0].Id;
        var entry2Id = today.Entries[1].Id;

        await schedule.PickAsync(entry1Id, new PickScheduleTaskRequest { TodoItemId = task.Id, StepIds = [stepId] });
        await schedule.PickAsync(entry2Id, new PickScheduleTaskRequest { TodoItemId = task.Id, StepIds = [stepId] });

        // 在第二个日程块点击完成步骤
        var afterComplete = await schedule.ToggleStepAsync(entry2Id, stepId);
        Assert.NotNull(afterComplete);

        var e1 = afterComplete!.Entries.Single(e => e.Id == entry1Id);
        var e2 = afterComplete.Entries.Single(e => e.Id == entry2Id);
        Assert.Equal(ScheduleEntryState.Completed, e2.State);
        Assert.Equal(ScheduleEntryState.Completed, e1.State);
        Assert.NotNull(e1.CompletedAt);

        // 撤销步骤时，两个日程块都应同步退回 Scheduled
        var afterUndo = await schedule.ToggleStepAsync(entry1Id, stepId);
        Assert.NotNull(afterUndo);

        e1 = afterUndo!.Entries.Single(e => e.Id == entry1Id);
        e2 = afterUndo.Entries.Single(e => e.Id == entry2Id);
        Assert.Equal(ScheduleEntryState.Scheduled, e1.State);
        Assert.Equal(ScheduleEntryState.Scheduled, e2.State);
        Assert.NotNull(e1.CurrentStep);
        Assert.NotNull(e2.CurrentStep);
    }

    [Fact]
    public async Task ToggleStep_with_partial_overlap_completes_finished_sibling_and_advances_other()
    {
        var (conn, db, schedule, todo) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var task = await todo.CreateAsync(new CreateTodoRequest
        {
            Title = "多步骤任务",
            Steps = ["步骤一", "步骤二"],
        });
        var step1Id = task.Steps[0].Id;
        var step2Id = task.Steps[1].Id;

        await schedule.CreateManualEntryAsync(new CreateManualEntryRequest
        {
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(10, 0),
        });
        var today = await schedule.CreateManualEntryAsync(new CreateManualEntryRequest
        {
            StartTime = new TimeOnly(14, 0),
            EndTime = new TimeOnly(15, 0),
        });

        var entry1Id = today!.Entries[0].Id;
        var entry2Id = today.Entries[1].Id;

        await schedule.PickAsync(entry1Id, new PickScheduleTaskRequest { TodoItemId = task.Id, StepIds = [step1Id] });
        await schedule.PickAsync(entry2Id, new PickScheduleTaskRequest { TodoItemId = task.Id, StepIds = [step1Id, step2Id] });

        // 在 entry2 勾完步骤一：entry1 仅排了步骤一 → 同步完成；entry2 还有步骤二 → 保持 Scheduled 且推进到步骤二
        var afterStep1 = await schedule.ToggleStepAsync(entry2Id, step1Id);
        Assert.NotNull(afterStep1);

        var e1 = afterStep1!.Entries.Single(e => e.Id == entry1Id);
        var e2 = afterStep1.Entries.Single(e => e.Id == entry2Id);
        Assert.Equal(ScheduleEntryState.Completed, e1.State);
        Assert.Equal(ScheduleEntryState.Scheduled, e2.State);
        Assert.Equal(step2Id, e2.CurrentStep?.TodoStepId);
    }

    [Fact]
    public async Task CompleteEntry_syncs_sibling_entries_for_zero_step_task()
    {
        var (conn, db, schedule, todo) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var task = await todo.CreateAsync(new CreateTodoRequest { Title = "无步骤任务" });

        await schedule.CreateManualEntryAsync(new CreateManualEntryRequest
        {
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(10, 0),
        });
        var today = await schedule.CreateManualEntryAsync(new CreateManualEntryRequest
        {
            StartTime = new TimeOnly(14, 0),
            EndTime = new TimeOnly(15, 0),
        });

        var entry1Id = today!.Entries[0].Id;
        var entry2Id = today.Entries[1].Id;

        await schedule.PickAsync(entry1Id, new PickScheduleTaskRequest { TodoItemId = task.Id });
        await schedule.PickAsync(entry2Id, new PickScheduleTaskRequest { TodoItemId = task.Id });

        var afterDone = await schedule.CompleteEntryAsync(entry2Id);
        Assert.NotNull(afterDone);
        Assert.Equal(ScheduleEntryState.Completed, afterDone!.Entries.Single(e => e.Id == entry1Id).State);
        Assert.Equal(ScheduleEntryState.Completed, afterDone.Entries.Single(e => e.Id == entry2Id).State);

        var afterUndo = await schedule.CompleteEntryAsync(entry1Id);
        Assert.NotNull(afterUndo);
        Assert.Equal(ScheduleEntryState.Scheduled, afterUndo!.Entries.Single(e => e.Id == entry1Id).State);
        Assert.Equal(ScheduleEntryState.Scheduled, afterUndo.Entries.Single(e => e.Id == entry2Id).State);
    }

    [Fact]
    public async Task TodoService_ToggleStep_syncs_today_schedule_entries()
    {
        var (conn, db, schedule, todo) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var task = await todo.CreateAsync(new CreateTodoRequest
        {
            Title = "看板勾选联动",
            Steps = ["唯一子步骤"],
        });
        var stepId = task.Steps[0].Id;

        var today = await schedule.CreateManualEntryAsync(new CreateManualEntryRequest
        {
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(10, 0),
        });
        var entryId = today!.Entries[0].Id;
        await schedule.PickAsync(entryId, new PickScheduleTaskRequest { TodoItemId = task.Id, StepIds = [stepId] });

        await todo.ToggleStepAsync(task.Id, stepId);

        var entryInDb = await db.ScheduleEntries.SingleAsync(e => e.Id == entryId);
        Assert.Equal(ScheduleEntryState.Completed, entryInDb.State);
    }

    [Fact]
    public async Task GetToday_reconciles_stale_scheduled_entry_whose_steps_are_all_completed()
    {
        var (conn, db, schedule, todo) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var task = await todo.CreateAsync(new CreateTodoRequest
        {
            Title = "存量脏数据自愈",
            Steps = ["已完成步骤"],
        });
        var stepId = task.Steps[0].Id;

        var today = await schedule.CreateManualEntryAsync(new CreateManualEntryRequest
        {
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(10, 0),
        });
        var entryId = today!.Entries[0].Id;
        await schedule.PickAsync(entryId, new PickScheduleTaskRequest { TodoItemId = task.Id, StepIds = [stepId] });

        // 模拟历史上直接把步骤标成完成但日程条目停留在 Scheduled 的脏数据
        var stepEntity = await db.TodoSteps.SingleAsync(s => s.Id == stepId);
        stepEntity.IsCompleted = true;
        await db.SaveChangesAsync();

        var refreshed = await schedule.GetTodayAsync();
        var healed = refreshed.Entries.Single(e => e.Id == entryId);
        Assert.Equal(ScheduleEntryState.Completed, healed.State);
    }
}
