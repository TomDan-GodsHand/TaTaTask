using TaTaTask.Models.Dtos;
using TaTaTask.Models.Enums;

namespace TaTaTask.Client.Services;

public interface ITodoService
{
    Task<List<TodoItemDto>> GetBoardAsync(string? search = null);
    Task<TodoItemDto> CreateAsync(CreateTodoRequest request);
    Task<TodoItemDto?> UpdateAsync(int id, UpdateTodoRequest request);
    Task<bool> DeleteAsync(int id);
    Task<TodoItemDto> ChangeStatusAsync(int id, TodoStatus status, string? frozenReason = null, bool resetSteps = false);
    Task<TodoItemDto?> AddStepAsync(int todoId, string title);
    Task<DashboardStatsDto> GetStatsAsync();
    Task<TodoItemDto?> ToggleStepAsync(int todoId, int stepId);
    Task<TodoItemDto?> DeleteStepAsync(int todoId, int stepId);
    Task<TodoItemDto> ArchiveAsync(int id);
    Task<List<TodoItemDto>> GetArchivedAsync(string? tag, DateTime? from, DateTime? to, string? q);
    Task<UserSettingsDto> GetUserSettingsAsync();
    Task<TodoItemDto?> UpdateStepAsync(int todoId, int stepId, string title);
    Task ReorderStepsAsync(int todoId, List<int> stepIds);
    Task<TodoItemDto?> LinkStepAsync(int todoId, int stepId, int? linkedTodoItemId);
    Task<TodoItemDto?> PromoteStepToTaskAsync(int todoId, int stepId);
}
