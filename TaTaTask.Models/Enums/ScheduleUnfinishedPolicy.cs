namespace TaTaTask.Models.Enums;

/// <summary>生成模式（Generate）规则的未完成任务跨天处理策略。</summary>
public enum ScheduleUnfinishedPolicy
{
    /// <summary>自动顺延：保留未完成的旧卡并在下次命中规则时直接复用，不新建重复卡（默认）。</summary>
    CarryOver = 0,

    /// <summary>手动确认：旧卡留在「昨日未完成」列表等待处置；今日该时段先待定，不自动新建重复卡。</summary>
    Prompt = 1,

    /// <summary>当日作废：跨天后未完成的生成卡自动从看板删除（日程历史保留快照），下次正常生成新卡。</summary>
    Discard = 2,

    /// <summary>保留并新建：未完成的旧卡留在看板并进入「昨日未完成」，下次命中照常生成新卡。</summary>
    KeepAndRecreate = 3,
}
