namespace TaTaTask.Models.Entities;

public class TodoStep
{
    public int Id { get; set; }
    public int TodoItemId { get; set; }
    public int UserId { get; set; }

    public string Title { get; set; } = string.Empty;
    public bool IsCompleted { get; set; }
    public DateTime? DueDate { get; set; }
    public int SortOrder { get; set; }

    /// <summary>关联的独立任务 Id（可选）。关联后步骤完成状态由该任务是否已完成单向驱动。</summary>
    public int? LinkedTodoItemId { get; set; }

    public TodoItem? TodoItem { get; set; }
    public TodoItem? LinkedTodoItem { get; set; }
}
