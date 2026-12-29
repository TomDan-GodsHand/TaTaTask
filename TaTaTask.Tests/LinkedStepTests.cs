using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using TaTaTask.Data;
using TaTaTask.Models.Dtos;
using TaTaTask.Models.Dtos.Api;
using TaTaTask.Models.Entities;
using TaTaTask.Models.Enums;
using TaTaTask.Services;
using Xunit;

namespace TaTaTask.Tests;

public sealed class LinkedStepTests : IClassFixture<ApiFixture>
{
    private readonly ApiFixture _fixture;

    public LinkedStepTests(ApiFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class FakeCurrentUser(int userId) : ICurrentUser
    {
        public int? UserId { get; } = userId;
        public string? Username => "link-tester";
        public bool IsAuthenticated => true;
        public bool IsAdmin => false;
    }

    private static async Task<(SqliteConnection Conn, AppDbContext Db, ServerTodoService Todo, ServerScheduleService Schedule)> CreateContextAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(conn)
            .Options;
        var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var user = new User { Username = "link-tester", PasswordHash = "unused", TimeZoneId = "Asia/Shanghai" };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var current = new FakeCurrentUser(user.Id);
        return (conn, db, new ServerTodoService(db, current), new ServerScheduleService(db, current));
    }

    [Fact]
    public async Task Link_to_incomplete_and_done_tasks_advances_parent_without_auto_completing()
    {
        var (conn, db, todo, _) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var parent = await todo.CreateAsync(new CreateTodoRequest { Title = "父任务", Steps = ["等待子任务"] });
        var child = await todo.CreateAsync(new CreateTodoRequest { Title = "子任务" });
        var stepId = parent.Steps[0].Id;

        var linked = await todo.LinkStepAsync(parent.Id, stepId, child.Id);
        Assert.NotNull(linked);
        Assert.Equal(TodoStatus.NotStarted, linked!.Status);
        Assert.False(linked.Steps[0].IsCompleted);
        Assert.Equal(child.Id, linked.Steps[0].LinkedTodoItemId);
        Assert.Equal("子任务", linked.Steps[0].LinkedTaskTitle);
        Assert.Equal(TodoStatus.NotStarted, linked.Steps[0].LinkedTaskStatus);

        // 完成子任务 → 父任务步骤自动完成，父任务从 NotStarted 推进到 InProgress，不自动 Done
        await todo.ChangeStatusAsync(child.Id, TodoStatus.Done);
        var board = await todo.GetBoardAsync();
        var updatedParent = board.Single(t => t.Id == parent.Id);
        Assert.True(updatedParent.Steps[0].IsCompleted);
        Assert.Equal(TodoStatus.InProgress, updatedParent.Status);
        Assert.Equal(TodoStatus.Done, updatedParent.Steps[0].LinkedTaskStatus);

        // 反向引用可见
        var updatedChild = board.Single(t => t.Id == child.Id);
        var refInfo = Assert.Single(updatedChild.ReferencedBy);
        Assert.Equal(parent.Id, refInfo.TodoItemId);
        Assert.Equal(stepId, refInfo.StepId);

        // 关联到已完成的任务时立即同步步骤为已完成，父任务推到 InProgress
        var parent2 = await todo.CreateAsync(new CreateTodoRequest { Title = "父任务2", Steps = ["步骤"] });
        var linked2 = await todo.LinkStepAsync(parent2.Id, parent2.Steps[0].Id, child.Id);
        Assert.True(linked2!.Steps[0].IsCompleted);
        Assert.Equal(TodoStatus.InProgress, linked2.Status);
    }

    [Fact]
    public async Task Shared_dependency_syncs_multiple_parents_on_complete_and_reopen()
    {
        var (conn, db, todo, _) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var shared = await todo.CreateAsync(new CreateTodoRequest { Title = "共享前置" });
        var p1 = await todo.CreateAsync(new CreateTodoRequest { Title = "父1", Steps = ["等共享"] });
        var p2 = await todo.CreateAsync(new CreateTodoRequest { Title = "父2", Steps = ["等共享"] });

        await todo.LinkStepAsync(p1.Id, p1.Steps[0].Id, shared.Id);
        await todo.LinkStepAsync(p2.Id, p2.Steps[0].Id, shared.Id);

        await todo.ChangeStatusAsync(shared.Id, TodoStatus.Done);
        var board = await todo.GetBoardAsync();
        Assert.True(board.Single(t => t.Id == p1.Id).Steps[0].IsCompleted);
        Assert.True(board.Single(t => t.Id == p2.Id).Steps[0].IsCompleted);
        Assert.Equal(2, board.Single(t => t.Id == shared.Id).ReferencedBy.Count);

        // 撤回共享任务 → 两个父任务步骤都退回未完成
        await todo.ChangeStatusAsync(shared.Id, TodoStatus.InProgress);
        board = await todo.GetBoardAsync();
        Assert.False(board.Single(t => t.Id == p1.Id).Steps[0].IsCompleted);
        Assert.False(board.Single(t => t.Id == p2.Id).Steps[0].IsCompleted);
    }

    [Fact]
    public async Task Step_gate_blocks_done_until_linked_task_completes()
    {
        var (conn, db, todo, _) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var parent = await todo.CreateAsync(new CreateTodoRequest { Title = "发布", Steps = ["通过验收"] });
        var child = await todo.CreateAsync(new CreateTodoRequest { Title = "QA验收" });
        await todo.LinkStepAsync(parent.Id, parent.Steps[0].Id, child.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            todo.ChangeStatusAsync(parent.Id, TodoStatus.Done));

        await todo.ChangeStatusAsync(child.Id, TodoStatus.Done);
        var doneParent = await todo.ChangeStatusAsync(parent.Id, TodoStatus.Done);
        Assert.Equal(TodoStatus.Done, doneParent.Status);
    }

    [Fact]
    public async Task Reopen_propagates_up_multi_level_chain()
    {
        var (conn, db, todo, _) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var a = await todo.CreateAsync(new CreateTodoRequest { Title = "A", Steps = ["依赖B"] });
        var b = await todo.CreateAsync(new CreateTodoRequest { Title = "B", Steps = ["依赖C"] });
        var c = await todo.CreateAsync(new CreateTodoRequest { Title = "C" });

        await todo.LinkStepAsync(a.Id, a.Steps[0].Id, b.Id);
        await todo.LinkStepAsync(b.Id, b.Steps[0].Id, c.Id);

        await todo.ChangeStatusAsync(c.Id, TodoStatus.Done);
        await todo.ChangeStatusAsync(b.Id, TodoStatus.Done);
        await todo.ChangeStatusAsync(a.Id, TodoStatus.Done);

        // 撤回 C → B 退回 InProgress → A 也退回 InProgress，各自步骤未完成
        await todo.ChangeStatusAsync(c.Id, TodoStatus.InProgress);
        var board = await todo.GetBoardAsync();
        Assert.Equal(TodoStatus.InProgress, board.Single(t => t.Id == b.Id).Status);
        Assert.False(board.Single(t => t.Id == b.Id).Steps[0].IsCompleted);
        Assert.Null(board.Single(t => t.Id == b.Id).DoneAt);
        Assert.Equal(TodoStatus.InProgress, board.Single(t => t.Id == a.Id).Status);
        Assert.False(board.Single(t => t.Id == a.Id).Steps[0].IsCompleted);
        Assert.Null(board.Single(t => t.Id == a.Id).DoneAt);
    }

    [Fact]
    public async Task Archived_parent_is_protected_and_resynced_on_unarchive()
    {
        var (conn, db, todo, _) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var parent = await todo.CreateAsync(new CreateTodoRequest { Title = "归档父", Steps = ["关联子"] });
        var child = await todo.CreateAsync(new CreateTodoRequest { Title = "子任务" });
        await todo.LinkStepAsync(parent.Id, parent.Steps[0].Id, child.Id);

        await todo.ChangeStatusAsync(child.Id, TodoStatus.Done);
        await todo.ChangeStatusAsync(parent.Id, TodoStatus.Done);
        await todo.ArchiveAsync(parent.Id);

        // 撤回子任务时，已归档父任务保持历史不变
        await todo.ChangeStatusAsync(child.Id, TodoStatus.InProgress);
        var archived = await db.TodoItems.Include(t => t.Steps).SingleAsync(t => t.Id == parent.Id);
        Assert.True(archived.IsArchived);
        Assert.Equal(TodoStatus.Done, archived.Status);
        Assert.True(archived.Steps.Single().IsCompleted);
    }

    [Fact]
    public async Task Manual_toggle_is_blocked_and_reset_steps_preserves_linked_step()
    {
        var (conn, db, todo, schedule) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var parent = await todo.CreateAsync(new CreateTodoRequest { Title = "父", Steps = ["普通步骤", "关联步骤"] });
        var child = await todo.CreateAsync(new CreateTodoRequest { Title = "子" });
        var plainStepId = parent.Steps[0].Id;
        var linkedStepId = parent.Steps[1].Id;

        await todo.LinkStepAsync(parent.Id, linkedStepId, child.Id);
        await todo.ChangeStatusAsync(child.Id, TodoStatus.Done);
        await todo.ToggleStepAsync(parent.Id, plainStepId);

        await Assert.ThrowsAsync<InvalidOperationException>(() => todo.ToggleStepAsync(parent.Id, linkedStepId));

        // 排入今日日程也不能手动勾选关联步骤
        var today = await schedule.CreateManualEntryAsync(new CreateManualEntryRequest
        {
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(10, 0),
        });
        var entryId = today!.Entries[0].Id;
        await schedule.PickAsync(entryId, new PickScheduleTaskRequest
        {
            TodoItemId = parent.Id,
            StepIds = [plainStepId, linkedStepId],
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => schedule.ToggleStepAsync(entryId, linkedStepId));

        // resetSteps 只重置普通步骤，关联步骤保留
        var reset = await todo.ChangeStatusAsync(parent.Id, TodoStatus.NotStarted, resetSteps: true);
        Assert.False(reset.Steps.Single(s => s.Id == plainStepId).IsCompleted);
        Assert.True(reset.Steps.Single(s => s.Id == linkedStepId).IsCompleted);
    }

    [Fact]
    public async Task Cycle_self_link_and_archived_target_are_rejected()
    {
        var (conn, db, todo, _) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var a = await todo.CreateAsync(new CreateTodoRequest { Title = "A", Steps = ["s1"] });
        var b = await todo.CreateAsync(new CreateTodoRequest { Title = "B", Steps = ["s1"] });
        var c = await todo.CreateAsync(new CreateTodoRequest { Title = "C", Steps = ["s1"] });
        var archivedTask = await todo.CreateAsync(new CreateTodoRequest { Title = "已归档" });
        await todo.ChangeStatusAsync(archivedTask.Id, TodoStatus.Done);
        await todo.ArchiveAsync(archivedTask.Id);

        // 自关联
        await Assert.ThrowsAsync<InvalidOperationException>(() => todo.LinkStepAsync(a.Id, a.Steps[0].Id, a.Id));
        // 关联已归档任务
        await Assert.ThrowsAsync<InvalidOperationException>(() => todo.LinkStepAsync(a.Id, a.Steps[0].Id, archivedTask.Id));

        // A → B → C，再尝试 C → A 形成环
        await todo.LinkStepAsync(a.Id, a.Steps[0].Id, b.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => todo.LinkStepAsync(b.Id, b.Steps[0].Id, a.Id));
        await todo.LinkStepAsync(b.Id, b.Steps[0].Id, c.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => todo.LinkStepAsync(c.Id, c.Steps[0].Id, a.Id));
    }

    [Fact]
    public async Task Promote_step_creates_task_inheriting_metadata_and_rejects_duplicate()
    {
        var (conn, db, todo, _) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var due = new DateTime(2026, 12, 30, 18, 0, 0);
        var parent = await todo.CreateAsync(new CreateTodoRequest
        {
            Title = "父任务",
            Tags = "工作,重要",
            Priority = 3,
            DueDate = due,
            DueWarningHours = 12,
            Steps = ["待办步骤", "已完成步骤"],
        });
        var pendingStep = parent.Steps[0];
        var doneStep = parent.Steps[1];
        await todo.ToggleStepAsync(parent.Id, doneStep.Id);

        var afterPending = await todo.PromoteStepToTaskAsync(parent.Id, pendingStep.Id);
        var linkedPending = afterPending!.Steps.Single(s => s.Id == pendingStep.Id);
        Assert.NotNull(linkedPending.LinkedTodoItemId);

        var board = await todo.GetBoardAsync();
        var promotedPending = board.Single(t => t.Id == linkedPending.LinkedTodoItemId!.Value);
        Assert.Equal("待办步骤", promotedPending.Title);
        Assert.Equal("工作,重要", promotedPending.Tags);
        Assert.Equal(3, promotedPending.Priority);
        Assert.Equal(due, promotedPending.DueDate);
        Assert.Equal(12, promotedPending.DueWarningHours);
        Assert.Equal(TodoStatus.NotStarted, promotedPending.Status);

        var afterDone = await todo.PromoteStepToTaskAsync(parent.Id, doneStep.Id);
        var linkedDone = afterDone!.Steps.Single(s => s.Id == doneStep.Id);
        Assert.Equal(TodoStatus.Done, linkedDone.LinkedTaskStatus);

        // 重复转为任务被拒绝
        await Assert.ThrowsAsync<InvalidOperationException>(() => todo.PromoteStepToTaskAsync(parent.Id, pendingStep.Id));
    }

    [Fact]
    public async Task Deleting_linked_task_detaches_referencing_step_and_preserves_state()
    {
        var (conn, db, todo, _) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var parent = await todo.CreateAsync(new CreateTodoRequest { Title = "父", Steps = ["关联步骤"] });
        var child = await todo.CreateAsync(new CreateTodoRequest { Title = "会被删除的子任务" });
        await todo.LinkStepAsync(parent.Id, parent.Steps[0].Id, child.Id);
        await todo.ChangeStatusAsync(child.Id, TodoStatus.Done);

        await todo.DeleteAsync(child.Id);

        var board = await todo.GetBoardAsync();
        var step = board.Single(t => t.Id == parent.Id).Steps.Single();
        Assert.Null(step.LinkedTodoItemId);
        Assert.Equal("关联步骤", step.Title);
        Assert.True(step.IsCompleted);

        // 退化为普通步骤后可重新手动勾选
        var toggled = await todo.ToggleStepAsync(parent.Id, step.Id);
        Assert.False(toggled!.Steps.Single().IsCompleted);
    }

    [Fact]
    public async Task Completing_linked_child_in_schedule_completes_parent_today_entry()
    {
        var (conn, db, todo, schedule) = await CreateContextAsync();
        await using var _ = conn;
        await using var __ = db;

        var parent = await todo.CreateAsync(new CreateTodoRequest { Title = "父日程任务", Steps = ["靠子任务完成"] });
        var child = await todo.CreateAsync(new CreateTodoRequest { Title = "子日程任务", Steps = ["执行"] });
        await todo.LinkStepAsync(parent.Id, parent.Steps[0].Id, child.Id);

        await schedule.CreateManualEntryAsync(new CreateManualEntryRequest { StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(10, 0) });
        var today = await schedule.CreateManualEntryAsync(new CreateManualEntryRequest { StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(11, 0) });
        var parentEntryId = today!.Entries[0].Id;
        var childEntryId = today.Entries[1].Id;

        await schedule.PickAsync(parentEntryId, new PickScheduleTaskRequest { TodoItemId = parent.Id, StepIds = [parent.Steps[0].Id] });
        await schedule.PickAsync(childEntryId, new PickScheduleTaskRequest { TodoItemId = child.Id, StepIds = [child.Steps[0].Id] });

        var after = await schedule.ToggleStepAsync(childEntryId, child.Steps[0].Id);
        Assert.NotNull(after);
        Assert.Equal(ScheduleEntryState.Completed, after!.Entries.Single(e => e.Id == childEntryId).State);
        Assert.Equal(ScheduleEntryState.Completed, after.Entries.Single(e => e.Id == parentEntryId).State);
        Assert.True(after.Entries.Single(e => e.Id == parentEntryId).Steps.Single().IsCompleted);

        // 父任务本身仍保持 InProgress（不自动进 Done）
        var board = await todo.GetBoardAsync();
        Assert.Equal(TodoStatus.InProgress, board.Single(t => t.Id == parent.Id).Status);
    }

    [Fact]
    public async Task External_REST_API_and_MCP_support_link_promote_excludeLinked_unarchive_and_permissions()
    {
        using var writer = _fixture.Client(_fixture.Writer);
        using var reader = _fixture.Client(_fixture.Reader);
        using var other = _fixture.Client(_fixture.Other);

        // 创建父、子任务
        var parentResp = await writer.PostAsJsonAsync("/api/v1/tasks", new CreateTaskRequest { Title = "API父任务", Steps = ["一步"] });
        Assert.Equal(HttpStatusCode.Created, parentResp.StatusCode);
        var parent = (await parentResp.Content.ReadFromJsonAsync<TaskDto>())!;

        var childResp = await writer.PostAsJsonAsync("/api/v1/tasks", new CreateTaskRequest { Title = "API子任务" });
        Assert.Equal(HttpStatusCode.Created, childResp.StatusCode);
        var child = (await childResp.Content.ReadFromJsonAsync<TaskDto>())!;

        // 关联步骤
        var linkResp = await writer.PutAsJsonAsync($"/api/v1/tasks/{parent.Id}/steps/{parent.Steps[0].Id}/link", new LinkTaskStepRequest { LinkedTaskId = child.Id });
        Assert.Equal(HttpStatusCode.OK, linkResp.StatusCode);
        var linked = (await linkResp.Content.ReadFromJsonAsync<TaskDto>())!;
        Assert.Equal(child.Id, linked.Steps[0].LinkedTaskId);

        // excludeLinked=true 排除被关联子任务
        var filtered = (await reader.GetFromJsonAsync<PagedResult<TaskDto>>($"/api/v1/tasks?q=API&excludeLinked=true"))!;
        Assert.Contains(filtered.Items, t => t.Id == parent.Id);
        Assert.DoesNotContain(filtered.Items, t => t.Id == child.Id);

        // 只读令牌 403
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync($"/api/v1/tasks/{parent.Id}/steps/{parent.Steps[0].Id}/link", new LinkTaskStepRequest { LinkedTaskId = null })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsync($"/api/v1/tasks/{parent.Id}/steps/{parent.Steps[0].Id}/promote", null)).StatusCode);

        // 跨用户隔离 404
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"/api/v1/tasks/{parent.Id}/steps/{parent.Steps[0].Id}/link", new LinkTaskStepRequest { LinkedTaskId = null })).StatusCode);

        // 显式修改关联步骤完成态返回 409
        Assert.Equal(HttpStatusCode.Conflict, (await writer.PutAsJsonAsync($"/api/v1/tasks/{parent.Id}/steps/{parent.Steps[0].Id}/completion", new StepCompletionRequest { Completed = true })).StatusCode);

        // 完成子任务 → 归档父任务 → 撤回子任务 → 取消归档父任务时重新对齐并退回 inProgress
        Assert.Equal(HttpStatusCode.OK, (await writer.PostAsJsonAsync($"/api/v1/tasks/{child.Id}/status", new ChangeTaskStatusRequest { Status = "done" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await writer.PostAsJsonAsync($"/api/v1/tasks/{parent.Id}/status", new ChangeTaskStatusRequest { Status = "done" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await writer.PostAsync($"/api/v1/tasks/{parent.Id}/archive", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await writer.PostAsJsonAsync($"/api/v1/tasks/{child.Id}/status", new ChangeTaskStatusRequest { Status = "inProgress" })).StatusCode);

        var unarchivedResp = await writer.PostAsync($"/api/v1/tasks/{parent.Id}/unarchive", null);
        Assert.Equal(HttpStatusCode.OK, unarchivedResp.StatusCode);
        var unarchived = (await unarchivedResp.Content.ReadFromJsonAsync<TaskDto>())!;
        Assert.Equal("inProgress", unarchived.Status);
        Assert.False(unarchived.Steps[0].IsCompleted);

        // MCP 工具测试
        var http = _fixture.Client(_fixture.Writer);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
        }, http);
        await using var mcp = await McpClient.CreateAsync(transport);

        var tools = await mcp.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "link_task_step");
        Assert.Contains(tools, t => t.Name == "promote_task_step");

        var added = await mcp.CallToolAsync("add_task_step", new Dictionary<string, object?>
        {
            ["taskId"] = parent.Id,
            ["title"] = "MCP步骤",
        });
        Assert.False(added.IsError == true);
        var steps = added.StructuredContent!.Value.GetProperty("steps");
        var newStepId = steps[steps.GetArrayLength() - 1].GetProperty("id").GetInt32();

        var promoted = await mcp.CallToolAsync("promote_task_step", new Dictionary<string, object?>
        {
            ["taskId"] = parent.Id,
            ["stepId"] = newStepId,
        });
        Assert.False(promoted.IsError == true);
        var promotedSteps = promoted.StructuredContent!.Value.GetProperty("steps");
        var promotedStep = promotedSteps[promotedSteps.GetArrayLength() - 1];
        Assert.True(promotedStep.TryGetProperty("linkedTaskId", out var lid) && lid.ValueKind == System.Text.Json.JsonValueKind.Number);

        var unlinked = await mcp.CallToolAsync("link_task_step", new Dictionary<string, object?>
        {
            ["taskId"] = parent.Id,
            ["stepId"] = newStepId,
            ["linkedTaskId"] = null,
        });
        Assert.False(unlinked.IsError == true);
    }
}
