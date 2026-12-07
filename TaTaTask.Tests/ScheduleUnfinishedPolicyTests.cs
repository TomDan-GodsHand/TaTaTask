using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaTaTask.Data;
using TaTaTask.Models.Dtos;
using TaTaTask.Models.Entities;
using TaTaTask.Models.Enums;
using TaTaTask.Services;
using Xunit;

namespace TaTaTask.Tests;

public sealed class ScheduleUnfinishedPolicyTests
{
    private sealed class FakeCurrentUser(int userId) : ICurrentUser
    {
        public int? UserId { get; } = userId;
        public string? Username => "policy-tester";
        public bool IsAuthenticated => true;
        public bool IsAdmin => false;
    }

    private static async Task<(SqliteConnection Conn, AppDbContext Db, ServerScheduleService Schedule, int UserId, DateOnly Today)> CreateContextAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(conn)
            .Options;
        var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        var user = new User { Username = "policy-tester", PasswordHash = "unused", TimeZoneId = "Asia/Shanghai" };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var tz = UserTime.Resolve(user.TimeZoneId);
        var today = UserTime.Today(tz);
        var current = new FakeCurrentUser(user.Id);
        return (conn, db, new ServerScheduleService(db, current), user.Id, today);
    }

    private static async Task<(ScheduleRule Rule, TodoItem Task, ScheduleEntry YesterdayEntry)> SeedYesterdayUnfinishedAsync(
        AppDbContext db, int userId, DateOnly today, ScheduleUnfinishedPolicy policy, bool completeFirstStep = false)
    {
        var yesterday = today.AddDays(-1);
        var now = DateTime.UtcNow.AddDays(-1);

        var rule = new ScheduleRule
        {
            UserId = userId,
            Title = $"规则-{policy}",
            Mode = ScheduleRuleMode.Generate,
            UnfinishedPolicy = policy,
            DaysOfWeek = ScheduleDays.All,
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(10, 0),
            Tags = "日常",
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
            Steps =
            [
                new ScheduleRuleStep { Title = "步骤一", SortOrder = 1 },
                new ScheduleRuleStep { Title = "步骤二", SortOrder = 2 },
            ],
        };
        db.ScheduleRules.Add(rule);
        await db.SaveChangesAsync();

        var step1 = new TodoStep { UserId = userId, Title = "步骤一", SortOrder = 1, IsCompleted = completeFirstStep };
        var step2 = new TodoStep { UserId = userId, Title = "步骤二", SortOrder = 2, IsCompleted = false };
        var task = new TodoItem
        {
            UserId = userId,
            Title = rule.Title,
            Tags = rule.Tags,
            Status = completeFirstStep ? TodoStatus.InProgress : TodoStatus.NotStarted,
            SourceRuleId = rule.Id,
            SortOrder = 1,
            CreatedAt = now,
            UpdatedAt = now,
            Steps = [step1, step2],
        };

        var entry = new ScheduleEntry
        {
            UserId = userId,
            Date = yesterday,
            RuleId = rule.Id,
            StartTime = rule.StartTime,
            EndTime = rule.EndTime,
            State = ScheduleEntryState.Scheduled,
            TodoItem = task,
            TitleSnapshot = task.Title,
            CreatedAt = now,
            UpdatedAt = now,
            Steps =
            [
                new ScheduleEntryStep { TodoStep = step1, SortOrder = 1 },
                new ScheduleEntryStep { TodoStep = step2, SortOrder = 2 },
            ],
        };
        db.ScheduleEntries.Add(entry);
        await db.SaveChangesAsync();

        return (rule, task, entry);
    }

    [Fact]
    public async Task Migrations_have_no_pending_model_changes()
    {
        var (conn, db, _, _, _) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task CarryOver_policy_reuses_unfinished_task_and_hides_yesterday_entry()
    {
        var (conn, db, schedule, userId, today) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var (rule, oldTask, oldEntry) = await SeedYesterdayUnfinishedAsync(
            db, userId, today, ScheduleUnfinishedPolicy.CarryOver, completeFirstStep: true);

        var dto = await schedule.GetTodayAsync();

        // 看板不重复建卡
        Assert.Equal(1, await db.TodoItems.CountAsync(t => t.SourceRuleId == rule.Id));
        // 昨日条目已自动标记处理，不再进昨日未完成
        Assert.Empty(dto.Unfinished);
        var refreshedOld = await db.ScheduleEntries.FindAsync(oldEntry.Id);
        Assert.NotNull(refreshedOld?.HandledAt);

        // 今日条目直接复用旧卡，且只排入未完成的「步骤二」
        var todayEntry = Assert.Single(dto.Entries);
        Assert.Equal(ScheduleEntryState.Scheduled, todayEntry.State);
        Assert.Equal(oldTask.Id, todayEntry.TodoItemId);
        var onlyStep = Assert.Single(todayEntry.Steps);
        Assert.Equal("步骤二", onlyStep.Title);
    }

    [Fact]
    public async Task Prompt_policy_waits_for_decision_and_generates_after_delete_or_manual_trigger()
    {
        var (conn, db, schedule, userId, today) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var (rule, oldTask, oldEntry) = await SeedYesterdayUnfinishedAsync(
            db, userId, today, ScheduleUnfinishedPolicy.Prompt);

        var dto = await schedule.GetTodayAsync();

        // 不自动建第二张卡
        Assert.Equal(1, await db.TodoItems.CountAsync(t => t.SourceRuleId == rule.Id));
        Assert.Single(dto.Unfinished);
        var todayEntry = Assert.Single(dto.Entries);
        Assert.Equal(ScheduleEntryState.Pending, todayEntry.State);
        Assert.Null(todayEntry.TodoItemId);

        // 删除昨日未完成任务后，今日待定条目自动生成新卡
        var afterDelete = await schedule.DeleteEntryTaskAsync(oldEntry.Id);
        Assert.NotNull(afterDelete);
        Assert.Empty(afterDelete!.Unfinished);
        var generatedToday = Assert.Single(afterDelete.Entries);
        Assert.Equal(ScheduleEntryState.Scheduled, generatedToday.State);
        Assert.NotNull(generatedToday.TodoItemId);
        Assert.NotEqual(oldTask.Id, generatedToday.TodoItemId);
        Assert.Equal(1, await db.TodoItems.CountAsync(t => t.SourceRuleId == rule.Id));
    }

    [Fact]
    public async Task Prompt_policy_allows_manual_generate_while_keeping_yesterday_unfinished()
    {
        var (conn, db, schedule, userId, today) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var (rule, oldTask, _) = await SeedYesterdayUnfinishedAsync(
            db, userId, today, ScheduleUnfinishedPolicy.Prompt);

        var dto = await schedule.GetTodayAsync();
        var pendingEntry = Assert.Single(dto.Entries);
        Assert.Equal(ScheduleEntryState.Pending, pendingEntry.State);

        var afterGen = await schedule.GenerateEntryTaskAsync(pendingEntry.Id);
        Assert.NotNull(afterGen);
        var scheduled = Assert.Single(afterGen!.Entries);
        Assert.Equal(ScheduleEntryState.Scheduled, scheduled.State);
        Assert.NotEqual(oldTask.Id, scheduled.TodoItemId);
        Assert.Equal(2, await db.TodoItems.CountAsync(t => t.SourceRuleId == rule.Id));
    }

    [Fact]
    public async Task Discard_policy_deletes_yesterday_unfinished_task_even_if_in_progress()
    {
        var (conn, db, schedule, userId, today) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var (rule, oldTask, oldEntry) = await SeedYesterdayUnfinishedAsync(
            db, userId, today, ScheduleUnfinishedPolicy.Discard, completeFirstStep: true);

        var dto = await schedule.GetTodayAsync();

        // 昨日未完成卡已被自动删除，今天生成了全新的卡
        Assert.Null(await db.TodoItems.FindAsync(oldTask.Id));
        Assert.Empty(dto.Unfinished);

        var refreshedOld = await db.ScheduleEntries.FindAsync(oldEntry.Id);
        Assert.NotNull(refreshedOld?.HandledAt);
        Assert.True(refreshedOld!.IsTaskDeleted);
        Assert.Equal(rule.Title, refreshedOld.TitleSnapshot);

        var todayEntry = Assert.Single(dto.Entries);
        Assert.Equal(ScheduleEntryState.Scheduled, todayEntry.State);
        Assert.NotNull(todayEntry.TodoItemId);
        Assert.Equal(1, await db.TodoItems.CountAsync(t => t.SourceRuleId == rule.Id));
    }

    [Fact]
    public async Task KeepAndRecreate_policy_creates_new_card_and_carry_over_avoids_orphan_card()
    {
        var (conn, db, schedule, userId, today) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var (rule, oldTask, oldEntry) = await SeedYesterdayUnfinishedAsync(
            db, userId, today, ScheduleUnfinishedPolicy.KeepAndRecreate);

        var dto = await schedule.GetTodayAsync();
        Assert.Equal(2, await db.TodoItems.CountAsync(t => t.SourceRuleId == rule.Id));
        Assert.Single(dto.Unfinished);
        var todayEntry = Assert.Single(dto.Entries);
        Assert.NotEqual(oldTask.Id, todayEntry.TodoItemId);

        // 用户在昨日未完成点「排进今天」：撤掉今天未动过的新卡并换入旧卡，不留孤儿卡
        var afterCarry = await schedule.CarryOverAsync(oldEntry.Id);
        Assert.NotNull(afterCarry);
        Assert.Empty(afterCarry!.Unfinished);
        var carriedToday = Assert.Single(afterCarry.Entries);
        Assert.Equal(oldTask.Id, carriedToday.TodoItemId);
        Assert.Equal(1, await db.TodoItems.CountAsync(t => t.SourceRuleId == rule.Id));
    }
}
